using Bast.Application.Performance;
using Bast.Domain;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bast.Tests;

public class PerformanceTests
{
    private sealed class FakeSource(Platform platform) : IPerformanceSource
    {
        public Platform Platform => platform;
        public bool IsAvailable => true;
        public string Capabilities => "teste";
        public int Calls { get; private set; }
        public string? Limitation { get; set; }
        public Func<MetricRequest, MetricResult> Make { get; set; } = r => new MetricResult(r.PublicationId) { Views = 1000, Likes = 50 };

        public Task<MetricBatch> CollectAsync(IReadOnlyList<MetricRequest> requests, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new MetricBatch(requests.Select(Make).ToList(), Limitation));
        }
    }

    /// <summary>Vídeo publicado numa rede, há <paramref name="daysAgo"/> dias.</summary>
    private static (Video Video, Publication Publication) Published(TestEnvironment env, string title, double duration, double daysAgo,
        Platform platform = Platform.YouTube, VideoLane lane = VideoLane.Standard, string externalId = "")
    {
        var at = env.Time.GetUtcNow().UtcDateTime.AddDays(-daysAgo);
        var video = new Video
        {
            Id = Guid.NewGuid(), FolderName = title, State = VideoState.Published, RelativePath = title, ContentHash = Guid.NewGuid().ToString("N"),
            CaptionText = title + "\n\n#gta6", DurationSeconds = duration, Width = lane == VideoLane.YouTubeHorizontal ? 1920 : 1080,
            Height = lane == VideoLane.YouTubeHorizontal ? 1080 : 1920, Lane = lane, VideoFileName = "v.mp4", CaptionFileName = "legenda.txt",
        };
        var publication = new Publication
        {
            Id = Guid.NewGuid(), VideoId = video.Id, Platform = platform, ExternalId = externalId.Length > 0 ? externalId : Guid.NewGuid().ToString("N"),
            IdempotencyKey = Guid.NewGuid().ToString("N"),
        };
        foreach (var state in new[] { PublicationState.Validating, PublicationState.Scheduled, PublicationState.Uploading, PublicationState.Processing, PublicationState.Published })
        {
            publication.TransitionTo(state, at);
        }

        using var db = env.DbFactory.CreateDbContext();
        db.Videos.Add(video);
        db.Publications.Add(publication);
        db.SaveChanges();
        return (video, publication);
    }

    [Fact]
    public async Task Collector_keeps_history_respects_the_interval_and_records_limitations()
    {
        using var env = new TestEnvironment();
        Published(env, "Novo", 30, 2);
        Published(env, "Velho", 30, 40);
        Published(env, "Muito velho", 30, 120); // fora dos 90 dias
        var source = new FakeSource(Platform.YouTube) { Limitation = "sem Analytics" };
        var collector = new PerformanceCollector(env.DbFactory, [source], env.Time, NullLogger<PerformanceCollector>.Instance);

        Assert.Equal(2, await collector.CollectAsync(false, default));
        Assert.Equal(0, await collector.CollectAsync(false, default)); // ainda não deu o intervalo
        Assert.Equal("sem Analytics", collector.LastLimitation[Platform.YouTube]);

        env.Time.Advance(TimeSpan.FromHours(13));
        Assert.Equal(1, await collector.CollectAsync(false, default)); // só o de 2 dias (12 h); o de 40 dias é semanal
        Assert.Equal(2, await collector.CollectAsync(true, default)); // "Coletar agora"

        using var db = env.DbFactory.CreateDbContext();
        Assert.Equal(5, db.PerformanceSnapshots.Count());
        Assert.All(db.PerformanceSnapshots, s => Assert.Equal("sem Analytics", s.Note));
        Assert.Equal(TimeSpan.FromHours(12), PerformanceCollector.Interval(TimeSpan.FromDays(3)));
        Assert.Equal(TimeSpan.FromDays(7), PerformanceCollector.Interval(TimeSpan.FromDays(45)));
    }

    [Fact]
    public async Task Manual_numbers_go_to_history_and_negative_values_are_refused()
    {
        using var env = new TestEnvironment();
        var (video, _) = Published(env, "Corte", 20, 10);
        var collector = new PerformanceCollector(env.DbFactory, [], env.Time, NullLogger<PerformanceCollector>.Instance);

        Assert.False((await collector.AddManualAsync(video.Id, Platform.TikTok, new MetricResult(Guid.Empty) { Views = -1 }, default)).Ok);
        Assert.True((await collector.AddManualAsync(video.Id, Platform.TikTok, new MetricResult(Guid.Empty) { Views = 5000, Shares = 40 }, default)).Ok);
        using var db = env.DbFactory.CreateDbContext();
        var snapshot = Assert.Single(db.PerformanceSnapshots);
        Assert.Equal("manual", snapshot.Source);
        Assert.Null(snapshot.PublicationId); // TikTok sem publicação automática
        Assert.Null(snapshot.Likes); // não informado continua não informado
    }

    [Fact]
    public async Task Analyzer_uses_week_views_and_finds_patterns_only_with_enough_videos()
    {
        using var env = new TestEnvironment();
        var analyzer = new PerformanceAnalyzer(env.DbFactory, env.Workspace, env.Time);
        // 4 verticais curtos (15–30 s) muito acima de 4 longos (60–90 s), todos com mais de 7 dias.
        var source = new FakeSource(Platform.YouTube);
        var views = new Dictionary<Guid, long>();
        for (var i = 0; i < 4; i++) views[Published(env, $"Curto {i}", 20, 10 + i).Publication.Id] = 10_000 + i * 100;
        for (var i = 0; i < 4; i++) views[Published(env, $"Longo {i}", 70, 10 + i).Publication.Id] = 2_000 + i * 100;
        source.Make = r => new MetricResult(r.PublicationId) { Views = views[r.PublicationId], Likes = 100, Comments = 10, Shares = 5 };
        var collector = new PerformanceCollector(env.DbFactory, [source], env.Time, NullLogger<PerformanceCollector>.Instance);
        await collector.CollectAsync(false, default);

        var rows = await analyzer.RowsAsync(default);
        Assert.Equal(8, rows.Count);
        Assert.All(rows, r => Assert.NotNull(r.MatureViews));
        Assert.All(rows, r => Assert.Equal("edição manual", r.Features["origem"]));

        var insights = PerformanceAnalyzer.Insights(rows);
        var shortOnes = Assert.Single(insights, i => i.Metric == "views" && i.Group == "15–30 s");
        Assert.True(shortOnes.Ratio >= 1.25);
        Assert.Equal("baixa", shortOnes.Confidence); // 4 vídeos no grupo
        Assert.Contains("Correlação, não causa", shortOnes.Text);
        Assert.DoesNotContain(insights, i => i.Metric == "views" && i.Group == "60–90 s"); // só 2 grupos: o de baixo é o espelho

        // Com menos de 6 vídeos no formato, nenhum padrão.
        Assert.Empty(PerformanceAnalyzer.Insights(rows.Take(5).ToList()));

        var report = await analyzer.SaveAsync(default);
        Assert.Equal(8, report["total_videos"]!.GetValue<int>());
        Assert.True(File.Exists(Path.Combine(analyzer.Folder, "APRENDIZADOS.md")));
        Assert.Contains("15–30 s", File.ReadAllText(Path.Combine(analyzer.Folder, "APRENDIZADOS.md")));
    }

    [Fact]
    public async Task Young_videos_stay_out_of_the_views_comparison_until_they_have_a_week()
    {
        using var env = new TestEnvironment();
        var analyzer = new PerformanceAnalyzer(env.DbFactory, env.Workspace, env.Time);
        Published(env, "Recente", 20, 2);
        var collector = new PerformanceCollector(env.DbFactory, [new FakeSource(Platform.YouTube)], env.Time, NullLogger<PerformanceCollector>.Instance);
        await collector.CollectAsync(false, default);
        var row = Assert.Single(await analyzer.RowsAsync(default));
        Assert.Null(row.MatureViews);

        // Coletas ao longo da semana: a de ~7 dias vira a referência, mesmo com coletas depois.
        for (var i = 0; i < 12; i++)
        {
            env.Time.Advance(TimeSpan.FromHours(12));
            await collector.CollectAsync(true, default);
        }

        row = Assert.Single(await analyzer.RowsAsync(default));
        Assert.Equal(1000, row.Views7d);
        Assert.Contains((await analyzer.ReportAsync(default))["limitacoes"]!.AsArray(), l => l!.ToString().Contains("Retenção"));
    }
}
