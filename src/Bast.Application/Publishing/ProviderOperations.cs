using Bast.Application.Persistence;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;

namespace Bast.Application.Publishing;

/// <summary>Textos dos alertas críticos (Telegram). Nunca citam tokens, chaves ou IDs de conta.</summary>
public static class ProviderAlerts
{
    public static string ManualRequired(Video video, Publication publication, string? reason) =>
        publication.Platform == Platform.TikTok && publication.Provider == ProviderNames.Buffer
            ? $"✋ TikTok sem publicação automática: {video.FolderName}\n{reason}\nNada foi reenviado. Publique pelo app (ou pelo lembrete do Buffer) e marque no painel."
            : $"✋ Ação manual necessária: {video.FolderName} em {publication.Platform} ({publication.Provider})\n{reason}\nNada é reenviado automaticamente; resolva no painel.";

    public static string Blocked(Video video, Publication publication, string provider) =>
        $"🛑 Reenvio bloqueado: {video.FolderName} em {publication.Platform} ({provider})\n{publication.LastError}\n" +
        "Pode ter sido publicado. Confira a rede e, no painel (Fila), marque \"Saiu na rede\" ou \"Não saiu\".";

    public static string StuckAtProvider(Video video, Publication publication, string provider) =>
        $"⏳ Parado no {provider}: {video.FolderName} em {publication.Platform}\n" +
        $"Aceito em {publication.SubmittedAtUtc:dd/MM HH:mm} UTC e ainda não publicado (situação: {publication.ProviderStatus ?? "desconhecida"}). " +
        "O sistema continua consultando, sem reenviar. Confira a fila do provedor.";

    public static string PermanentFailure(Video video, Publication publication) =>
        $"❌ Falha definitiva: {video.FolderName} em {publication.Platform} ({publication.Provider})\n{publication.LastError}";

    public static string ProviderDisconnected(string provider, string reason) =>
        $"🔌 {provider} desconectado: {reason}\nAs publicações por ele ficam em espera (nada vai por outro provedor). Reconecte no painel.";

    public static string ChannelUnavailable(string provider, Platform platform, string reason) =>
        $"📵 {provider}: canal do {platform} indisponível. {reason}\nAs publicações dessa rede por ele ficam em espera.";

    public static string InstagramFailuresRising(int failures, int total, string provider) =>
        $"📉 Instagram ({provider}): {failures} falhas em {total} envios nas últimas 24 h. Veja o card de monitoramento no painel.";
}

/// <summary>Resolução manual de publicações bloqueadas ou que pedem ação (botões do painel).</summary>
public sealed class ReconciliationCommands(IDbContextFactory<BastDbContext> factory, TimeProvider time, ProviderReliability reliability)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public enum Resolution
    {
        /// <summary>O usuário conferiu: está publicado na rede.</summary>
        Published,
        /// <summary>O usuário conferiu: não saiu. Vira FAILED, e "Tentar de novo" volta a enviar.</summary>
        NotPublished,
        /// <summary>Desiste desta rede para este vídeo.</summary>
        Cancel,
    }

    /// <returns>(ok, mensagem).</returns>
    public async Task<(bool Ok, string Message)> ResolveAsync(Guid publicationId, Resolution resolution, string? url, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var publication = await db.Publications.Include(p => p.Video).FirstOrDefaultAsync(p => p.Id == publicationId, ct);
        if (publication is null) return (false, "Publicação não encontrada.");
        if (publication.State is not (PublicationState.NeedsReconciliation or PublicationState.ManualRequired))
        {
            return (false, $"Só publicações bloqueadas ou aguardando ação manual podem ser resolvidas aqui (estado atual: {publication.State}).");
        }

        var now = Now;
        var before = publication.State;
        switch (resolution)
        {
            case Resolution.Published:
                publication.TransitionTo(PublicationState.Published, now);
                publication.LastError = null;
                if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps)
                {
                    publication.ExternalUrl = link.ToString();
                }

                break;
            case Resolution.NotPublished:
                publication.TransitionTo(PublicationState.Failed, now);
                publication.LastError = "Você conferiu que não foi publicado. Use \"Tentar de novo\" para enviar outra vez.";
                // Libera o reenvio: o envio anterior foi descartado por decisão do usuário.
                publication.ExternalId = null;
                publication.SubmittedAtUtc = null;
                publication.AttemptCount = Math.Max(1, publication.AttemptCount);
                break;
            default:
                publication.TransitionTo(PublicationState.Cancelled, now);
                publication.LastError = "Cancelada por você depois de conferir a rede.";
                break;
        }

        publication.NextRetryAtUtc = null;
        publication.UncertainSinceUtc = null;
        publication.ReconcileChecks = 0;
        reliability.AddEvent(db, PublishingEventKind.ManualResolution, publication.Platform, publication.Provider, publication.Id,
            $"{before} -> {publication.State}");
        await db.SaveChangesAsync(ct);
        return (true, resolution switch
        {
            Resolution.Published => "Marcado como publicado.",
            Resolution.NotPublished => "Marcado como não publicado. Use \"Tentar de novo\" no vídeo para reenviar.",
            _ => "Cancelado.",
        });
    }
}

public sealed record ProviderMetrics(
    Platform Platform,
    string Provider,
    int Attempted,
    int Confirmed,
    int Failed,
    int Unknown,
    int Pending,
    double? SuccessRate,
    double? AverageAttempts,
    double? AverageMinutesToPublish,
    IReadOnlyDictionary<string, int> ErrorCategories,
    int ManualInterventions,
    int DuplicatesPrevented,
    int MonitoringFailures,
    DateTime? LastPublishedAtUtc);

public sealed record ProviderComparison(ProviderMetrics? Meta, ProviderMetrics? Buffer, string Recommendation, string Explanation);

/// <summary>
/// Métricas de envio por rede e provedor, calculadas do histórico do banco (publicações, tentativas e eventos).
/// Pendente ou desconhecido nunca conta como sucesso; falha de monitoramento é contada à parte.
/// </summary>
public sealed class PublishingMetrics(IDbContextFactory<BastDbContext> factory)
{
    /// <summary>Envios concluídos (publicado, falha ou incerto) necessários antes de recomendar alguma coisa.</summary>
    public const int MinimumSample = 10;

    public async Task<IReadOnlyList<ProviderMetrics>> ComputeAsync(DateTime? sinceUtc, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var publications = await db.Publications.AsNoTracking()
            .Where(p => !p.Simulated && (sinceUtc == null || p.CreatedAtUtc >= sinceUtc))
            .Select(p => new { p.Id, p.Platform, p.Provider, p.State, p.AttemptCount, p.StartedAtUtc, p.CompletedAtUtc })
            .ToListAsync(ct);
        var attempts = await db.PublicationAttempts.AsNoTracking()
            .Where(a => a.ErrorCode != null)
            .Select(a => new { a.PublicationId, a.ErrorCode })
            .ToListAsync(ct);
        var events = await db.PublishingEvents.AsNoTracking()
            .Where(e => e.PublicationId != null && (sinceUtc == null || e.AtUtc >= sinceUtc))
            .Select(e => new { e.PublicationId, e.Kind })
            .ToListAsync(ct);

        string ProviderOf(Platform platform, string? provider) => provider ?? ProviderNames.DefaultFor(platform);

        return publications
            .GroupBy(p => (p.Platform, Provider: ProviderOf(p.Platform, p.Provider)))
            .OrderBy(g => g.Key.Platform).ThenBy(g => g.Key.Provider)
            .Select(g =>
            {
                var groupIds = g.Select(p => p.Id).ToHashSet();
                var started = g.Where(p => p.AttemptCount > 0 || p.State is PublicationState.Published).ToList();
                var confirmed = g.Count(p => p.State == PublicationState.Published);
                var failed = g.Count(p => p.State == PublicationState.Failed && p.AttemptCount > 0);
                var unknown = g.Count(p => p.State is PublicationState.Unknown or PublicationState.NeedsReconciliation);
                var pending = g.Count(p => p.State is PublicationState.Uploading or PublicationState.Processing or PublicationState.ProviderQueued
                    or PublicationState.ManualRequired or PublicationState.RetryWait);
                var finished = confirmed + failed + unknown;
                var publishedTimes = g.Where(p => p.State == PublicationState.Published && p.StartedAtUtc != null && p.CompletedAtUtc != null)
                    .Select(p => (p.CompletedAtUtc!.Value - p.StartedAtUtc!.Value).TotalMinutes).ToList();
                var terminalAttempts = g.Where(p => p.State is PublicationState.Published or PublicationState.Failed && p.AttemptCount > 0)
                    .Select(p => (double)p.AttemptCount).ToList();
                var categories = attempts.Where(a => groupIds.Contains(a.PublicationId))
                    .GroupBy(a => a.ErrorCode!).ToDictionary(c => c.Key, c => c.Count());
                var groupEvents = events.Where(e => groupIds.Contains(e.PublicationId!.Value)).ToList();
                return new ProviderMetrics(
                    g.Key.Platform, g.Key.Provider,
                    Attempted: started.Count,
                    Confirmed: confirmed,
                    Failed: failed,
                    Unknown: unknown,
                    Pending: pending,
                    SuccessRate: finished == 0 ? null : Math.Round((double)confirmed / finished, 3),
                    AverageAttempts: terminalAttempts.Count == 0 ? null : Math.Round(terminalAttempts.Average(), 2),
                    AverageMinutesToPublish: publishedTimes.Count == 0 ? null : Math.Round(publishedTimes.Average(), 1),
                    ErrorCategories: categories,
                    ManualInterventions: groupEvents.Count(e => e.Kind is PublishingEventKind.ManualActionRequired or PublishingEventKind.ManualResolution),
                    DuplicatesPrevented: groupEvents.Count(e => e.Kind == PublishingEventKind.DuplicatePrevented),
                    MonitoringFailures: groupEvents.Count(e => e.Kind == PublishingEventKind.MonitoringFailed),
                    LastPublishedAtUtc: g.Where(p => p.State == PublicationState.Published).Max(p => p.CompletedAtUtc));
            })
            .ToList();
    }

    /// <summary>
    /// Instagram: Meta (histórico + controle) x Buffer. Recomenda só com amostra suficiente; a migração é decisão do usuário.
    /// </summary>
    public async Task<ProviderComparison> CompareInstagramAsync(CancellationToken ct)
    {
        var all = await ComputeAsync(null, ct);
        var meta = all.FirstOrDefault(m => m.Platform == Platform.Instagram && m.Provider == ProviderNames.Meta);
        var buffer = all.FirstOrDefault(m => m.Platform == Platform.Instagram && m.Provider == ProviderNames.Buffer);
        return Recommend(meta, buffer);
    }

    public static ProviderComparison Recommend(ProviderMetrics? meta, ProviderMetrics? buffer)
    {
        int Finished(ProviderMetrics? m) => m is null ? 0 : m.Confirmed + m.Failed + m.Unknown;
        if (Finished(buffer) < MinimumSample || Finished(meta) < MinimumSample)
        {
            return new ProviderComparison(meta, buffer, "amostra_insuficiente",
                $"São necessários pelo menos {MinimumSample} envios concluídos em cada provedor (Meta: {Finished(meta)}, Buffer: {Finished(buffer)}). " +
                "Pendentes e desconhecidos não contam como sucesso.");
        }

        var metaRate = meta!.SuccessRate ?? 0;
        var bufferRate = buffer!.SuccessRate ?? 0;
        var bufferUnknownRate = (double)buffer.Unknown / Finished(buffer);
        var metaUnknownRate = (double)meta.Unknown / Finished(meta);
        if (bufferRate >= metaRate + 0.05 && bufferUnknownRate <= metaUnknownRate + 0.02)
        {
            return new ProviderComparison(meta, buffer, "migrar",
                $"Buffer confirmou {bufferRate:P0} contra {metaRate:P0} da Meta, sem mais incertezas. A troca é decisão sua (Painel → Buffer → Provedores).");
        }

        return new ProviderComparison(meta, buffer, "manter",
            $"Meta {metaRate:P0} x Buffer {bufferRate:P0} (incertos: Meta {metaUnknownRate:P0}, Buffer {bufferUnknownRate:P0}). Sem ganho claro: manter a Meta.");
    }
}
