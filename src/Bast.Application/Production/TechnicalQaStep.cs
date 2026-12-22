using System.Text.Json;
using System.Text.Json.Nodes;
using Bast.Domain;

namespace Bast.Application.Production;

/// <summary>
/// Etapa 7a: revisão técnica independente dos arquivos finais (analisa os arquivos renderizados, não o plano):
/// abre, duração, resolução, FPS, áudio, loudness, true peak, clipping, tela preta, congelamento e silêncio
/// (qa.py), mais a folha de quadros de cada arquivo para a revisão visual. Loudness ou pico fora do alvo é corrigido
/// sozinho só no áudio (o vídeo é copiado sem perda), guardando a versão anterior em "anterior", no máximo 2 vezes.
/// O que não se corrige sozinho (tela preta, arquivo que não abre, resolução errada) para o job em revisão humana.
/// </summary>
public sealed class TechnicalQaStep(IProductionTools tools) : IProductionStep
{
    public const string StepName = "qa-tecnico";
    public const string ReportFile = "qa-tecnico.json";
    private const int MaxAudioFixes = 2;

    public string Name => StepName;
    public string Title => "Revisão técnica dos arquivos finais";
    public ProductionStatus Status => ProductionStatus.QualityCheck;

    /// <summary>Arquivos finais do job: o horizontal e os verticais (sem versões anteriores nem trechos brutos).</summary>
    public static List<(string Path, string Mode)> FinalFiles(string workFolder)
    {
        var list = new List<(string, string)>();
        var horizontal = Path.Combine(workFolder, ProductionFolders.Horizontal);
        if (Directory.Exists(horizontal)) list.AddRange(Directory.GetFiles(horizontal, "* - horizontal.mp4").Order().Select(f => (f, "horizontal")));
        var vertical = Path.Combine(workFolder, ProductionFolders.Vertical);
        if (Directory.Exists(vertical)) list.AddRange(Directory.GetFiles(vertical, "* - vertical.mp4").Order().Select(f => (f, "vertical")));
        return list;
    }

    public async Task<string> RunAsync(StepContext context, CancellationToken ct)
    {
        if (tools.Ffmpeg is null || tools.Ffprobe is null) throw new ProductionStepException("ffmpeg/ffprobe não encontrados.", retry: true);
        var files = FinalFiles(context.WorkFolder);
        if (files.Count == 0) throw new ProductionStepException("Nenhum arquivo final para revisar (horizontal ou verticais).");

        var report = Path.Combine(context.WorkFolder, ProductionFolders.Report);
        Directory.CreateDirectory(report);
        var results = new JsonArray();
        var blocking = new List<string>();
        foreach (var (file, i) in files.Select((f, i) => (f, i)))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file.Path);
            var qa = await RunQaAsync(file.Path, file.Mode, report, ct);
            var fixes = 0;
            while (NeedsAudioFix(qa) && fixes < MaxAudioFixes)
            {
                fixes++;
                context.Log($"{name}: loudness {qa["loudness_lufs"]} LUFS / pico {qa["true_peak_dbtp"]} dBTP fora do alvo; corrigindo só o áudio (tentativa {fixes}).",
                    program: "ffmpeg", file: name);
                await FixAudioAsync(file.Path, ct);
                qa = await RunQaAsync(file.Path, file.Mode, report, ct);
            }

            var status = qa["status"]?.ToString() ?? "REPROVADO";
            var problems = (qa["problems"] as JsonArray ?? []).Select(p => p!.ToString()).ToList();
            var warnings = (qa["warnings"] as JsonArray ?? []).Select(p => p!.ToString()).ToList();
            if (status == "REPROVADO") blocking.Add($"{name}: {string.Join(" ", problems)}");
            results.Add(new JsonObject
            {
                ["arquivo"] = Path.GetRelativePath(context.WorkFolder, file.Path),
                ["modo"] = file.Mode,
                ["status"] = status,
                ["duracao_s"] = qa["duration_s"]?.DeepClone(),
                ["resolucao"] = $"{qa["width"]}x{qa["height"]}",
                ["fps"] = qa["fps"]?.DeepClone(),
                ["loudness_lufs"] = qa["loudness_lufs"]?.DeepClone(),
                ["true_peak_dbtp"] = qa["true_peak_dbtp"]?.DeepClone(),
                ["correcoes_de_audio"] = fixes,
                ["problemas"] = new JsonArray(problems.Select(p => (JsonNode)p).ToArray()),
                ["avisos"] = new JsonArray(warnings.Select(p => (JsonNode)p).ToArray()),
                ["folha"] = qa["sheet"] is { } sheet ? Path.GetRelativePath(context.WorkFolder, sheet.ToString()) : null,
            });
            context.Log($"{name}: {status}" + (problems.Count > 0 ? " — " + string.Join(" ", problems) : "") +
                        (warnings.Count > 0 ? " (avisos: " + string.Join(" ", warnings) + ")" : ""), program: "qa.py", file: name);
            context.ReportProgress((i + 1) * 100 / files.Count);
        }

        var target = Path.Combine(report, ReportFile);
        await File.WriteAllTextAsync(target, new JsonObject { ["arquivos"] = results, ["gerado_em_utc"] = DateTime.UtcNow }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);

        var summary = $"{files.Count} arquivo(s): " + string.Join("; ", results.Select(r => $"{Path.GetFileName(r!["arquivo"]!.ToString())} {r["status"]}"));
        if (blocking.Count > 0) throw new ProductionReviewException("Revisão técnica reprovou: " + string.Join(" ", blocking), summary);
        return summary;
    }

    private async Task<JsonObject> RunQaAsync(string video, string mode, string reportFolder, CancellationToken ct)
    {
        var output = Path.Combine(reportFolder, $"qa - {Path.GetFileNameWithoutExtension(video)}.json");
        var result = await tools.RunScriptAsync("qa.py", [tools.Ffmpeg!, tools.Ffprobe!, video, output, mode], ct);
        if (!result.Ok || !File.Exists(output)) throw new ProductionStepException($"qa.py falhou em {Path.GetFileName(video)}: {result.ErrorSummary}", retry: true);
        return JsonNode.Parse(await File.ReadAllTextAsync(output, ct))!.AsObject();
    }

    /// <summary>Loudness integrado fora de -14 ±1 LUFS ou true peak acima de -1 dBTP.</summary>
    public static bool NeedsAudioFix(JsonObject qa)
    {
        var lufs = qa["loudness_lufs"]?.GetValue<double?>();
        var peak = qa["true_peak_dbtp"]?.GetValue<double?>();
        return (lufs is { } l && Math.Abs(l + 14) > 1) || (peak is { } p && p > -1.0);
    }

    /// <summary>Normaliza só o áudio (o vídeo é copiado). A versão anterior vai para "anterior".</summary>
    private async Task FixAudioAsync(string video, CancellationToken ct)
    {
        var partial = video + ".part.mp4";
        var result = await tools.RunAsync(tools.Ffmpeg!, ["-hide_banner", "-loglevel", "error", "-y", "-i", video, "-map", "0:v:0", "-map", "0:a:0",
            "-c:v", "copy", "-af", "loudnorm=I=-14:TP=-1.5:LRA=11,aresample=48000", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", partial], ct);
        if (!result.Ok || !File.Exists(partial)) throw new ProductionStepException($"Correção de áudio falhou: {result.ErrorSummary}", retry: true);
        var previous = Path.Combine(Path.GetDirectoryName(video)!, "anterior");
        Directory.CreateDirectory(previous);
        var keep = Path.Combine(previous, $"{Path.GetFileNameWithoutExtension(video)} (antes da correção de áudio {DateTime.Now:yyyyMMdd-HHmmss}).mp4");
        File.Move(video, keep);
        File.Move(partial, video);
    }
}
