using Bast.Application.Persistence;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Bast.Application.Performance;

/// <summary>Um vídeo publicado numa rede, para buscar as métricas.</summary>
public sealed record MetricRequest(Guid PublicationId, string ExternalId, DateTime PublishedAtUtc);

/// <summary>Números que a plataforma devolveu para uma publicação. Nulo = não informado.</summary>
public sealed record MetricResult(Guid PublicationId)
{
    public long? Views { get; init; }
    public long? Likes { get; init; }
    public long? Comments { get; init; }
    public long? Shares { get; init; }
    public long? Saves { get; init; }
    public long? SubscribersGained { get; init; }
    public long? Reach { get; init; }
    public long? Impressions { get; init; }
    public double? Ctr { get; init; }
    public double? AverageViewSeconds { get; init; }
    public double? AverageViewPercent { get; init; }
    public double? WatchMinutes { get; init; }
    public string? Note { get; init; }
}

/// <summary>Resultado de uma coleta numa rede: os números e o que a API não deixou buscar (ex.: falta de permissão).</summary>
public sealed record MetricBatch(IReadOnlyList<MetricResult> Results, string? Limitation = null);

/// <summary>Fonte de métricas de uma rede (API oficial). Só lê; nunca altera nada na conta.</summary>
public interface IPerformanceSource
{
    Platform Platform { get; }
    bool IsAvailable { get; }

    /// <summary>O que esta fonte consegue buscar hoje (e o que falta liberar), para o painel.</summary>
    string Capabilities { get; }

    Task<MetricBatch> CollectAsync(IReadOnlyList<MetricRequest> requests, CancellationToken ct);
}

/// <summary>
/// Coleta periódica das métricas dos vídeos publicados (até 90 dias): a cada 12 h na primeira semana, diária até
/// 30 dias e semanal depois. Cada coleta vira uma linha no histórico; nada é sobrescrito.
/// </summary>
public sealed class PerformanceCollector(IDbContextFactory<BastDbContext> factory, IEnumerable<IPerformanceSource> sources,
    TimeProvider time, ILogger<PerformanceCollector> logger)
{
    public const int MaxAgeDays = 90;
    private readonly Dictionary<Platform, string> _lastLimitation = [];

    public IReadOnlyDictionary<Platform, string> LastLimitation => _lastLimitation;
    public DateTime? LastRunUtc { get; private set; }
    public IEnumerable<IPerformanceSource> Sources => sources;

    /// <summary>Intervalo mínimo entre duas coletas da mesma publicação, pela idade dela.</summary>
    public static TimeSpan Interval(TimeSpan age) =>
        age < TimeSpan.FromDays(7) ? TimeSpan.FromHours(12) : age < TimeSpan.FromDays(30) ? TimeSpan.FromHours(24) : TimeSpan.FromDays(7);

    /// <returns>Quantas publicações ganharam uma coleta nova.</returns>
    public async Task<int> CollectAsync(bool force, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = now.AddDays(-MaxAgeDays);
        var published = await db.Publications.AsNoTracking()
            .Where(p => p.State == PublicationState.Published && !p.Simulated && p.ExternalId != null && p.ExternalId != ""
                        && p.CompletedAtUtc != null && p.CompletedAtUtc >= since)
            .Select(p => new { p.Id, p.VideoId, p.Platform, p.ExternalId, p.CompletedAtUtc })
            .ToListAsync(ct);
        var ids = published.Select(p => p.Id).ToList();
        var last = await db.PerformanceSnapshots.AsNoTracking()
            .Where(s => s.PublicationId != null && ids.Contains(s.PublicationId.Value) && s.Source == "api")
            .GroupBy(s => s.PublicationId!.Value)
            .Select(g => new { Id = g.Key, At = g.Max(s => s.CollectedAtUtc) })
            .ToDictionaryAsync(x => x.Id, x => x.At, ct);

        var collected = 0;
        foreach (var source in sources.Where(s => s.IsAvailable))
        {
            var due = published.Where(p => p.Platform == source.Platform)
                .Where(p => force || !last.TryGetValue(p.Id, out var at) || now - at >= Interval(now - p.CompletedAtUtc!.Value))
                .ToList();
            if (due.Count == 0) continue;

            MetricBatch batch;
            try
            {
                batch = await source.CollectAsync(due.Select(p => new MetricRequest(p.Id, p.ExternalId!, p.CompletedAtUtc!.Value)).ToList(), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _lastLimitation[source.Platform] = "Falha na coleta: " + ex.Message;
                logger.LogWarning("Desempenho: coleta do {Platform} falhou: {Error}", source.Platform, ex.Message);
                continue;
            }

            if (batch.Limitation is null) _lastLimitation.Remove(source.Platform);
            else _lastLimitation[source.Platform] = batch.Limitation;

            foreach (var r in batch.Results)
            {
                var p = due.FirstOrDefault(d => d.Id == r.PublicationId);
                if (p is null) continue;
                db.PerformanceSnapshots.Add(new PerformanceSnapshot
                {
                    VideoId = p.VideoId,
                    PublicationId = p.Id,
                    Platform = p.Platform,
                    CollectedAtUtc = now,
                    AgeHours = Math.Round((now - p.CompletedAtUtc!.Value).TotalHours, 1),
                    Source = "api",
                    Views = r.Views, Likes = r.Likes, Comments = r.Comments, Shares = r.Shares, Saves = r.Saves,
                    SubscribersGained = r.SubscribersGained, Reach = r.Reach, Impressions = r.Impressions, Ctr = r.Ctr,
                    AverageViewSeconds = r.AverageViewSeconds, AverageViewPercent = r.AverageViewPercent, WatchMinutes = r.WatchMinutes,
                    Note = r.Note ?? batch.Limitation,
                });
                collected++;
            }
        }

        await db.SaveChangesAsync(ct);
        LastRunUtc = now;
        if (collected > 0) logger.LogInformation("Desempenho: {Count} coleta(s) de métricas gravadas.", collected);
        return collected;
    }

    /// <summary>Números digitados pelo usuário (ex.: TikTok, que não tem API aberta). Também viram histórico.</summary>
    public async Task<(bool Ok, string Message)> AddManualAsync(Guid videoId, Platform platform, MetricResult values, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var video = await db.Videos.AsNoTracking().FirstOrDefaultAsync(v => v.Id == videoId, ct);
        if (video is null) return (false, "Vídeo não encontrado.");
        if (values.Views is < 0 || values.Likes is < 0 || values.Comments is < 0 || values.Shares is < 0 || values.Saves is < 0)
        {
            return (false, "Os números não podem ser negativos.");
        }

        var publication = await db.Publications.AsNoTracking().FirstOrDefaultAsync(p => p.VideoId == videoId && p.Platform == platform, ct);
        var now = time.GetUtcNow().UtcDateTime;
        var published = publication?.CompletedAtUtc ?? video.ScheduledAtUtc ?? now;
        db.PerformanceSnapshots.Add(new PerformanceSnapshot
        {
            VideoId = videoId,
            PublicationId = publication?.Id,
            Platform = platform,
            CollectedAtUtc = now,
            AgeHours = Math.Round(Math.Max(0, (now - published).TotalHours), 1),
            Source = "manual",
            Views = values.Views, Likes = values.Likes, Comments = values.Comments, Shares = values.Shares, Saves = values.Saves,
            SubscribersGained = values.SubscribersGained, Ctr = values.Ctr, AverageViewSeconds = values.AverageViewSeconds,
            AverageViewPercent = values.AverageViewPercent, Note = values.Note,
        });
        await db.SaveChangesAsync(ct);
        return (true, "Números registrados.");
    }
}
