using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Bast.Application.Persistence;
using Bast.Application.Production;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;

namespace Bast.Application.Performance;

/// <summary>Um vídeo numa rede, com as métricas mais recentes e as características usadas para achar padrões.</summary>
public sealed record PerformanceRow(
    Guid VideoId, Platform Platform, string Format, string Title, DateTime? PublishedAtUtc, double DurationSeconds,
    double AgeHours, long? Views, long? Views7d, double? Retention, double? AverageViewSeconds, double? Ctr,
    long? Likes, long? Comments, long? Shares, long? Saves, long? SubscribersGained, string Source,
    IReadOnlyDictionary<string, string> Features)
{
    /// <summary>Visualizações comparáveis: com 7 dias, ou as atuais de um vídeo que já tem 7 dias ou mais.</summary>
    public long? MatureViews => Views7d ?? (AgeHours >= 168 ? Views : null);

    public double? PerThousand(long? count) => count is null || Views is null or < 100 ? null : Math.Round(count.Value * 1000.0 / Views.Value, 2);

    public double? Engagement => Views is null or < 100 ? null
        : Math.Round(((Likes ?? 0) + (Comments ?? 0) + (Shares ?? 0)) * 1000.0 / Views.Value, 2);
}

/// <summary>Um padrão encontrado: um grupo com resultado bem acima ou abaixo da mediana do mesmo formato e rede.</summary>
public sealed record PerformanceInsight(
    string Cohort, string Dimension, string Group, string Metric, double Ratio, int GroupSize, int CohortSize,
    string Confidence, string Text);

/// <summary>
/// Procura padrões nos resultados reais: compara a mediana de cada grupo (duração, período, categoria, thumbnail,
/// título...) com a mediana do mesmo formato e rede. Regras para não tirar conclusão errada: grupos com menos de 3
/// vídeos e formatos com menos de 6 não geram padrão; cada padrão diz o tamanho da amostra e a confiança; é
/// correlação, não causa; views não são tratadas como qualidade (retenção e engajamento são medidas à parte).
/// </summary>
public sealed partial class PerformanceAnalyzer(IDbContextFactory<BastDbContext> factory, Workspace workspace, TimeProvider time)
{
    public const int MinGroup = 3;
    public const int MinCohort = 6;
    private const double Up = 1.25;
    private const double Down = 0.8;

    private static readonly (string Key, string Label, Func<PerformanceRow, double?> Value)[] Metrics =
    [
        ("views", "visualizações (7+ dias)", r => r.MatureViews),
        ("retencao", "retenção média (%)", r => r.Retention),
        ("engajamento", "curtidas+comentários+compartilhamentos por mil views", r => r.Engagement),
        ("compartilhamentos", "compartilhamentos por mil views", r => r.PerThousand(r.Shares)),
        ("salvamentos", "salvamentos por mil views", r => r.PerThousand(r.Saves)),
        ("inscritos", "inscritos por mil views", r => r.PerThousand(r.SubscribersGained)),
        ("ctr", "CTR da thumbnail (%)", r => r.Ctr),
    ];

    private static readonly Dictionary<string, string> DimensionLabels = new()
    {
        ["duracao"] = "Duração",
        ["periodo"] = "Período da publicação",
        ["dia"] = "Dia",
        ["categoria"] = "Categoria do corte",
        ["thumbnail"] = "Conceito da thumbnail",
        ["origem"] = "Origem",
        ["titulo_pergunta"] = "Título com pergunta",
        ["titulo_numero"] = "Título com número",
        ["titulo_caixa_alta"] = "Título com palavra em CAIXA ALTA",
        ["assunto"] = "Assunto",
        ["nota"] = "Nota de potencial (produção)",
    };

    public string Folder => Path.Combine(workspace.SystemPath, "desempenho");

    public async Task<List<PerformanceRow>> RowsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var snapshots = await db.PerformanceSnapshots.AsNoTracking().ToListAsync(ct);
        if (snapshots.Count == 0) return [];
        var videoIds = snapshots.Select(s => s.VideoId).Distinct().ToList();
        var videos = await db.Videos.AsNoTracking().Where(v => videoIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, ct);
        var publications = await db.Publications.AsNoTracking().Where(p => videoIds.Contains(p.VideoId))
            .Select(p => new { p.VideoId, p.Platform, p.CompletedAtUtc }).ToListAsync(ct);
        var tz = (await db.ScheduleSettings.AsNoTracking().FirstOrDefaultAsync(ct))?.TimeZoneId ?? "America/Sao_Paulo";
        var zone = TryZone(tz);
        var production = await ProductionFeaturesAsync(db, ct);

        var rows = new List<PerformanceRow>();
        foreach (var group in snapshots.GroupBy(s => (s.VideoId, s.Platform)))
        {
            if (!videos.TryGetValue(group.Key.VideoId, out var video)) continue;
            var latest = group.OrderByDescending(s => s.CollectedAtUtc).First();
            var week = group.Where(s => s.AgeHours is >= 120 and <= 240 && s.Views is not null)
                .OrderBy(s => Math.Abs(s.AgeHours - 168)).FirstOrDefault();
            var published = publications.FirstOrDefault(p => p.VideoId == video.Id && p.Platform == group.Key.Platform)?.CompletedAtUtc;
            var format = video.Lane == VideoLane.YouTubeHorizontal || video.Width > video.Height ? "horizontal" : "vertical";
            var title = Title(video.CaptionText);
            var features = Features(video, format, title, published, zone);
            if (production.TryGetValue(video.FolderName, out var extra)) foreach (var (k, v) in extra) features[k] = v;
            else features["origem"] = "edição manual";

            rows.Add(new PerformanceRow(video.Id, group.Key.Platform, format, title, published, video.DurationSeconds,
                latest.AgeHours, Latest(group, s => s.Views), week?.Views, Latest(group, s => s.AverageViewPercent),
                Latest(group, s => s.AverageViewSeconds), Latest(group, s => s.Ctr), Latest(group, s => s.Likes),
                Latest(group, s => s.Comments), Latest(group, s => s.Shares), Latest(group, s => s.Saves),
                Latest(group, s => s.SubscribersGained), latest.Source, features));
        }

        return rows;
    }

    /// <summary>Valor mais recente que a plataforma informou (uma coleta pode vir sem um número que a anterior trouxe).</summary>
    private static T? Latest<T>(IEnumerable<PerformanceSnapshot> group, Func<PerformanceSnapshot, T?> pick) where T : struct =>
        group.OrderByDescending(s => s.CollectedAtUtc).Select(pick).FirstOrDefault(v => v is not null);

    public static List<PerformanceInsight> Insights(IReadOnlyList<PerformanceRow> rows)
    {
        var insights = new List<PerformanceInsight>();
        foreach (var cohort in rows.GroupBy(r => (r.Platform, r.Format)))
        {
            var cohortName = $"{cohort.Key.Platform} {cohort.Key.Format}";
            foreach (var (key, label, value) in Metrics)
            {
                var measured = cohort.Select(r => (Row: r, Value: value(r))).Where(x => x.Value is not null).ToList();
                if (measured.Count < MinCohort) continue;
                var baseline = Median(measured.Select(x => x.Value!.Value));
                if (baseline <= 0) continue;

                foreach (var dimension in DimensionLabels.Keys)
                {
                    var groups = measured.Where(x => x.Row.Features.ContainsKey(dimension))
                        .GroupBy(x => x.Row.Features[dimension]).Where(g => g.Count() >= MinGroup).ToList();
                    if (groups.Count < 2) continue; // sem termo de comparação dentro da dimensão

                    var ratios = groups.ToDictionary(g => g.Key, g => Math.Round(Median(g.Select(x => x.Value!.Value)) / baseline, 2));
                    foreach (var g in groups)
                    {
                        var ratio = ratios[g.Key];
                        if (ratio is < Up and > Down) continue;
                        // Duas opções (sim/não): o lado de baixo é só o espelho do de cima.
                        if (groups.Count == 2 && ratio <= Down && ratios.Values.Any(r => r >= Up)) continue;
                        var n = g.Count();
                        var confidence = n >= 10 && measured.Count >= 20 ? "alta" : n >= 5 ? "média" : "baixa";
                        var direction = ratio >= Up ? "acima" : "abaixo";
                        var text = $"{cohortName}: {DimensionLabels[dimension]} = \"{g.Key}\" ficou {ratio.ToString("0.##", CultureInfo.GetCultureInfo("pt-BR"))}x a mediana " +
                                   $"em {label} ({direction}; {n} de {measured.Count} vídeos; confiança {confidence}). Correlação, não causa.";
                        insights.Add(new(cohortName, dimension, g.Key, key, ratio, n, measured.Count, confidence, text));
                    }
                }
            }
        }

        static int Rank(string c) => c switch { "alta" => 0, "média" => 1, _ => 2 };
        return insights.OrderBy(i => Rank(i.Confidence)).ThenByDescending(i => Math.Abs(Math.Log(i.Ratio))).ToList();
    }

    /// <summary>Relatório completo: resumo por formato, padrões, melhores e piores, e as limitações dos dados.</summary>
    public async Task<JsonObject> ReportAsync(CancellationToken ct)
    {
        var rows = await RowsAsync(ct);
        var insights = Insights(rows);
        var cohorts = new JsonArray();
        foreach (var c in rows.GroupBy(r => (r.Platform, r.Format)).OrderBy(c => c.Key.Platform.ToString()))
        {
            var mature = c.Where(r => r.MatureViews is not null).ToList();
            JsonArray Rank(IEnumerable<PerformanceRow> list) => new(list.Select(r => (JsonNode)new JsonObject
            {
                ["titulo"] = r.Title, ["views"] = r.MatureViews, ["retencao"] = r.Retention, ["engajamento"] = r.Engagement,
                ["duracao_s"] = Math.Round(r.DurationSeconds), ["caracteristicas"] = Features(r.Features),
            }).ToArray());
            cohorts.Add(new JsonObject
            {
                ["rede"] = c.Key.Platform.ToString(),
                ["formato"] = c.Key.Format,
                ["videos"] = c.Count(),
                ["com_7_dias"] = mature.Count,
                ["mediana_views_7d"] = mature.Count == 0 ? null : Median(mature.Select(r => (double)r.MatureViews!.Value)),
                ["mediana_retencao"] = MedianOrNull(c.Select(r => r.Retention)),
                ["mediana_engajamento"] = MedianOrNull(c.Select(r => r.Engagement)),
                ["melhores"] = Rank(mature.OrderByDescending(r => r.MatureViews).Take(5)),
                ["piores"] = Rank(mature.OrderBy(r => r.MatureViews).Take(Math.Min(5, Math.Max(0, mature.Count - 5)))),
            });
        }

        return new JsonObject
        {
            ["gerado_em_utc"] = time.GetUtcNow().UtcDateTime,
            ["regras"] = new JsonArray(
                $"Padrão só com {MinGroup}+ vídeos no grupo e {MinCohort}+ no formato; confiança baixa (<5), média (5–9) ou alta (10+ e formato com 20+).",
                "Correlação, não causa: use como referência para escolher, nunca como regra fixa.",
                "Visualizações não medem qualidade: compare também retenção e engajamento.",
                "Um vídeo isolado nunca muda uma regra; uma nota alta não garante que o vídeo vai viralizar."),
            ["total_videos"] = rows.Count,
            ["formatos"] = cohorts,
            ["padroes"] = new JsonArray(insights.Select(i => (JsonNode)new JsonObject
            {
                ["formato"] = i.Cohort, ["dimensao"] = i.Dimension, ["grupo"] = i.Group, ["metrica"] = i.Metric, ["razao"] = i.Ratio,
                ["n"] = i.GroupSize, ["n_formato"] = i.CohortSize, ["confianca"] = i.Confidence, ["texto"] = i.Text,
            }).ToArray()),
            ["limitacoes"] = new JsonArray(Limitations(rows).Select(l => (JsonNode)l).ToArray()),
        };
    }

    /// <summary>Grava aprendizados.json e APRENDIZADOS.md em SYSTEM\desempenho (lidos pela tarefa de produção).</summary>
    public async Task<JsonObject> SaveAsync(CancellationToken ct)
    {
        var report = await ReportAsync(ct);
        Directory.CreateDirectory(Folder);
        var json = Path.Combine(Folder, "aprendizados.json");
        await File.WriteAllTextAsync(json + ".part", report.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }), new UTF8Encoding(false), ct);
        File.Move(json + ".part", json, overwrite: true);
        await File.WriteAllTextAsync(Path.Combine(Folder, "APRENDIZADOS.md"), Markdown(report), new UTF8Encoding(false), ct);
        return report;
    }

    public static string Markdown(JsonObject report)
    {
        var sb = new StringBuilder("# Aprendizados de desempenho — Bast\n\n");
        foreach (var rule in report["regras"]!.AsArray()) sb.AppendLine($"- {rule}");
        sb.AppendLine().AppendLine("## Padrões encontrados").AppendLine();
        var patterns = report["padroes"]!.AsArray();
        if (patterns.Count == 0) sb.AppendLine("- Ainda não há dados suficientes para apontar padrões.");
        foreach (var p in patterns) sb.AppendLine($"- {p!["texto"]}");
        sb.AppendLine().AppendLine("## Por formato").AppendLine();
        foreach (var c in report["formatos"]!.AsArray())
        {
            sb.AppendLine($"### {c!["rede"]} {c["formato"]} — {c["videos"]} vídeo(s), {c["com_7_dias"]} com 7+ dias");
            sb.AppendLine($"Mediana: {c["mediana_views_7d"] ?? (JsonNode)"—"} views · retenção {c["mediana_retencao"] ?? (JsonNode)"—"} % · engajamento {c["mediana_engajamento"] ?? (JsonNode)"—"}/mil");
            foreach (var (key, title) in new[] { ("melhores", "Melhores"), ("piores", "Piores") })
            {
                var list = c[key]!.AsArray();
                if (list.Count == 0) continue;
                sb.AppendLine($"{title}:");
                foreach (var r in list) sb.AppendLine($"- {r!["titulo"]} — {r["views"]} views; {r["caracteristicas"]}");
            }

            sb.AppendLine();
        }

        var limits = report["limitacoes"]!.AsArray();
        if (limits.Count > 0)
        {
            sb.AppendLine("## Limitações dos dados").AppendLine();
            foreach (var l in limits) sb.AppendLine($"- {l}");
        }

        return sb.ToString();
    }

    private static IEnumerable<string> Limitations(List<PerformanceRow> rows)
    {
        if (rows.Count == 0) yield return "Nenhuma métrica coletada ainda.";
        if (rows.Any() && rows.All(r => r.Retention is null)) yield return "Retenção ainda não disponível (YouTube Analytics sem permissão ou Instagram sem insights).";
        if (rows.Any() && rows.All(r => r.Ctr is null)) yield return "CTR das thumbnails não disponível pela API: informe no painel quando quiser comparar.";
        var noViews = rows.Where(r => r.Views is null).GroupBy(r => r.Platform).ToList();
        foreach (var g in noViews) yield return $"{g.Key}: {g.Count()} vídeo(s) sem visualizações informadas pela API (ficam fora da comparação de visualizações).";
        var young = rows.Count(r => r.Views is not null && r.MatureViews is null);
        if (young > 0) yield return $"{young} vídeo(s) ainda sem 7 dias de publicados ficam fora da comparação de visualizações.";
    }

    private static Dictionary<string, string> Features(Video video, string format, string title, DateTime? published, TimeZoneInfo zone)
    {
        var f = new Dictionary<string, string>
        {
            ["duracao"] = Bucket(video.DurationSeconds, format),
            ["titulo_pergunta"] = title.Contains('?') ? "sim" : "não",
            ["titulo_numero"] = Digits().IsMatch(title) ? "sim" : "não",
            ["titulo_caixa_alta"] = Caps().IsMatch(title) ? "sim" : "não",
            ["assunto"] = (title + " " + video.CaptionText).Contains("gta", StringComparison.OrdinalIgnoreCase) ? "GTA" : "outros",
        };
        if (published is { } at)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(at, DateTimeKind.Utc), zone);
            f["periodo"] = local.Hour switch { < 6 => "madrugada", < 12 => "manhã", < 18 => "tarde", _ => "noite" };
            f["dia"] = local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "fim de semana" : "dia útil";
        }

        return f;
    }

    private static string Bucket(double seconds, string format) => format == "vertical"
        ? seconds switch { < 15 => "até 15 s", < 30 => "15–30 s", < 45 => "30–45 s", < 60 => "45–60 s", < 90 => "60–90 s", _ => "90 s ou mais" }
        : seconds switch { < 300 => "até 5 min", < 600 => "5–10 min", < 1200 => "10–20 min", _ => "20 min ou mais" };

    /// <summary>Características de quem veio da produção automática: categoria, nota e conceito da thumbnail.</summary>
    private static async Task<Dictionary<string, Dictionary<string, string>>> ProductionFeaturesAsync(BastDbContext db, CancellationToken ct)
    {
        var map = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var jobs = await db.ProductionJobs.AsNoTracking().Where(j => j.ReleasedFolders != null && j.WorkFolder != null)
            .Select(j => new { j.ReleasedFolders, j.WorkFolder }).ToListAsync(ct);
        foreach (var job in jobs)
        {
            JsonObject? report;
            try { report = await ApprovalStep.ReadReportAsync(job.WorkFolder!, ct); }
            catch (ProductionStepException) { continue; }
            if (report is null) continue;
            string? concept = null;
            var thumb = Path.Combine(job.WorkFolder!, ProductionFolders.Thumbnails, "thumbnail.json");
            if (File.Exists(thumb))
            {
                try { concept = JsonNode.Parse(await File.ReadAllTextAsync(thumb, ct))?["conceito"]?.ToString(); }
                catch (JsonException) { }
            }

            foreach (var file in report["arquivos"] as JsonArray ?? [])
            {
                var name = ProductionDecisions.FolderName(file!["arquivo"]!.ToString());
                var released = job.ReleasedFolders!.Split('\n').FirstOrDefault(r => r == name || r.StartsWith(name + " (", StringComparison.Ordinal));
                if (released is null) continue;
                var f = new Dictionary<string, string> { ["origem"] = "produção automática" };
                if (file["categoria"]?.ToString() is { Length: > 0 } category) f["categoria"] = category.ToLowerInvariant();
                if (file["nota"]?.GetValue<double>() is { } score) f["nota"] = score >= 8 ? "8 a 10" : score >= 6 ? "6 a 7" : "abaixo de 6";
                if (file["tipo"]?.ToString() == "horizontal" && concept is not null) f["thumbnail"] = "conceito " + concept;
                map[released] = f;
            }
        }

        return map;
    }

    private static string Title(string caption) =>
        caption.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

    private static string Features(IReadOnlyDictionary<string, string> f) =>
        string.Join(", ", f.Where(kv => DimensionLabels.ContainsKey(kv.Key)).Select(kv => $"{DimensionLabels[kv.Key].ToLowerInvariant()}: {kv.Value}"));

    public static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0) return 0;
        var mid = sorted.Count / 2;
        return Math.Round(sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2, 2);
    }

    private static double? MedianOrNull(IEnumerable<double?> values)
    {
        var list = values.Where(v => v is not null).Select(v => v!.Value).ToList();
        return list.Count == 0 ? null : Median(list);
    }

    private static TimeZoneInfo TryZone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }

    [GeneratedRegex(@"\d")]
    private static partial Regex Digits();

    [GeneratedRegex(@"\b\p{Lu}{4,}\b")]
    private static partial Regex Caps();
}
