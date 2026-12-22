using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Bast.Domain;

namespace Bast.Application.Production;

/// <summary>
/// Etapa 8: relatório final do job ("6 - relatorio\relatorio.json" e "RELATORIO.txt") com o que foi produzido, o
/// status de cada arquivo, os problemas encontrados, corrigidos e pendentes e onde estão os arquivos. Depois dela o
/// job espera a decisão no painel (aprovar, reprovar, reprocessar, revisar, liberar). Nada é publicado aqui.
/// </summary>
public sealed partial class ApprovalStep : IProductionStep
{
    public const string StepName = "aprovacao";
    public const string ReportFile = "relatorio.json";
    public const string ReportText = "RELATORIO.txt";

    public string Name => StepName;
    public string Title => "Relatório final e aprovação";
    public ProductionStatus Status => ProductionStatus.WaitingApproval;

    public static string ReportPath(string workFolder) => Path.Combine(workFolder, ProductionFolders.Report, ReportFile);

    public async Task<string> RunAsync(StepContext context, CancellationToken ct)
    {
        var work = context.WorkFolder;
        var report = Path.Combine(work, ProductionFolders.Report);
        var visual = await ReadAsync(Path.Combine(report, VisualQaStep.ReportFile), ct)
                     ?? throw new ProductionStepException("A revisão visual (qa-visual.json) não foi encontrada.");
        var technical = await ReadAsync(Path.Combine(report, TechnicalQaStep.ReportFile), ct)
                        ?? throw new ProductionStepException("A revisão técnica (qa-tecnico.json) não foi encontrada.");
        var plan = await ReadAsync(SelectionStep.PlanPath(work), ct) ?? new JsonObject();

        static string Key(string path) => path.Replace('\\', '/');
        var visualByFile = (visual["arquivos"] as JsonArray ?? []).Where(a => a is not null)
            .ToDictionary(a => Key(a!["arquivo"]?.ToString() ?? ""), a => a!, StringComparer.OrdinalIgnoreCase);
        var technicalByFile = (technical["arquivos"] as JsonArray ?? []).Where(a => a is not null)
            .ToDictionary(a => Key(a!["arquivo"]?.ToString() ?? ""), a => a!, StringComparer.OrdinalIgnoreCase);

        var found = new List<string>();
        var fixedList = new List<string>();
        var pending = new List<string>();
        var files = new JsonArray();
        var thumbnail = Path.Combine(work, ProductionFolders.Thumbnails, "thumbnail.png");
        var verticalPlans = plan["verticais"] as JsonArray ?? [];

        foreach (var (path, mode) in TechnicalQaStep.FinalFiles(work))
        {
            var relative = Key(Path.GetRelativePath(work, path));
            var name = Path.GetFileName(path);
            visualByFile.TryGetValue(relative, out var v);
            technicalByFile.TryGetValue(relative, out var t);
            var status = v?["status"]?.ToString() ?? "REVISAO";
            if (t?["status"]?.ToString() == "REPROVADO") status = "REPROVADO";

            foreach (var p in v?["problemas"] as JsonArray ?? [])
            {
                var text = $"{name} ({p?["t"]} s): {p?["descricao"]}";
                found.Add(text);
                if (p?["acao"]?.ToString() == "revisao_humana") pending.Add(text);
            }

            foreach (var p in (t?["problemas"] as JsonArray ?? []).Concat(t?["avisos"] as JsonArray ?? [])) found.Add($"{name}: {p}");
            // Correções de rodadas anteriores (a última revisão técnica já vê o arquivo corrigido): pelas cópias guardadas.
            var previous = Path.Combine(Path.GetDirectoryName(path)!, "anterior");
            var kept = Directory.Exists(previous)
                ? Directory.GetFiles(previous, Path.GetFileNameWithoutExtension(path) + " (antes da correção de áudio*").Length : 0;
            var fixes = Math.Max(t?["correcoes_de_audio"]?.GetValue<int>() ?? 0, kept);
            if (fixes > 0) fixedList.Add($"{name}: loudness/pico corrigidos só no áudio ({fixes}x; versão anterior em \"anterior\").");
            if (status != "APROVADO") pending.Add($"{name}: {status} na revisão.");

            var txt = Path.ChangeExtension(path, ".txt");
            var title = File.Exists(txt) ? (await File.ReadAllLinesAsync(txt, ct)).FirstOrDefault(l => l.Trim().Length > 0)?.Trim() : null;
            var item = new JsonObject
            {
                ["tipo"] = mode,
                ["arquivo"] = relative,
                ["caminho"] = path,
                ["status"] = status,
                ["titulo"] = title,
                ["legenda"] = File.Exists(txt) ? Key(Path.GetRelativePath(work, txt)) : null,
                ["duracao_s"] = t?["duracao_s"]?.DeepClone(),
                ["loudness_lufs"] = t?["loudness_lufs"]?.DeepClone(),
            };

            if (mode == "horizontal")
            {
                item["thumbnail"] = File.Exists(thumbnail) ? Key(Path.GetRelativePath(work, thumbnail)) : null;
                if (!File.Exists(thumbnail)) pending.Add($"{name}: sem thumbnail.png (o YouTube exige para o horizontal).");
            }
            else if (VerticalIndex(name) is { } index && index < verticalPlans.Count && verticalPlans[index] is JsonObject vp)
            {
                item["inicio_s"] = vp["inicio"]?.DeepClone();
                item["fim_s"] = vp["fim"]?.DeepClone();
                item["nota"] = vp["nota"]?.DeepClone();
                item["categoria"] = vp["categoria"]?.DeepClone();
            }

            files.Add(item);
        }

        if (files.Count == 0) throw new ProductionStepException("Nenhum arquivo final encontrado para o relatório.");

        var redone = RedoRounds(work);
        if (redone > 0) fixedList.Add($"Edição refeita {redone} vez(es) a pedido da revisão visual (versões anteriores em \"anterior\").");
        foreach (var alert in plan["alertas"] as JsonArray ?? []) { found.Add($"Alerta do plano: {alert}"); pending.Add($"Alerta do plano: {alert}"); }
        foreach (var s in plan["sensivel"] as JsonArray ?? [])
        {
            var text = $"Cena sensível {s?["inicio"]}–{s?["fim"]} s ({s?["tipo"]}, {s?["acao"]}): {s?["descricao"]}";
            found.Add(text);
            if (s?["acao"]?.ToString() != "cortar") pending.Add(text);
            else fixedList.Add(text + " — cortada.");
        }

        if (plan["revisao_humana"]?.GetValue<bool>() == true) pending.Add("O plano de edição pediu revisão humana.");

        var approved = files.Count(f => f!["status"]!.ToString() == "APROVADO");
        var autoOk = approved == files.Count && pending.Count == 0;
        var job = context.Job;
        var result = new JsonObject
        {
            ["original"] = new JsonObject { ["arquivo"] = job.SourceFileName, ["caminho"] = job.SourcePath, ["duracao_s"] = job.DurationSeconds },
            ["titulo"] = plan["titulo"]?.DeepClone(),
            ["resumo"] = plan["resumo"]?.DeepClone(),
            ["horizontal"] = files.Count(f => f!["tipo"]!.ToString() == "horizontal"),
            ["verticais"] = files.Count(f => f!["tipo"]!.ToString() == "vertical"),
            ["arquivos"] = files,
            ["problemas_encontrados"] = Strings(found),
            ["problemas_corrigidos"] = Strings(fixedList),
            ["problemas_pendentes"] = Strings(pending),
            ["aprovados"] = approved,
            ["liberavel_automatico"] = autoOk,
            ["pasta"] = work,
            ["gerado_em_utc"] = DateTime.UtcNow,
        };

        Directory.CreateDirectory(report);
        await WriteAtomicAsync(ReportPath(work), result.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), ct);
        await WriteAtomicAsync(Path.Combine(report, ReportText), Text(result), ct);
        context.Log($"Relatório: {approved}/{files.Count} arquivo(s) APROVADO(S), {pending.Count} pendência(s).", file: ReportText);

        return $"{approved} de {files.Count} arquivo(s) aprovados na revisão; {pending.Count} pendência(s)" +
               (autoOk ? "; pode ser liberado sem revisão humana." : "; precisa da sua decisão.");
    }

    /// <summary>Lê o relatório final do job, ou nulo se ainda não existe.</summary>
    public static async Task<JsonObject?> ReadReportAsync(string workFolder, CancellationToken ct) => await ReadAsync(ReportPath(workFolder), ct);

    private static async Task<JsonObject?> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        try { return JsonNode.Parse(await File.ReadAllTextAsync(path, ct)) as JsonObject; }
        catch (JsonException ex) { throw new ProductionStepException($"{Path.GetFileName(path)} inválido: {ex.Message}"); }
    }

    private static async Task WriteAtomicAsync(string path, string content, CancellationToken ct)
    {
        var partial = path + ".part";
        await File.WriteAllTextAsync(partial, content, new UTF8Encoding(false), ct);
        File.Move(partial, path, overwrite: true);
    }

    private static JsonArray Strings(IEnumerable<string> items) => new(items.Distinct().Select(i => (JsonNode)i).ToArray());

    private static int? VerticalIndex(string fileName) =>
        VerticalPrefix().Match(fileName) is { Success: true } m ? int.Parse(m.Groups[1].Value) - 1 : null;

    /// <summary>Rodadas de edição refeitas: as subpastas datadas de "anterior" (criadas pela revisão visual).</summary>
    public static int RedoRounds(string workFolder) =>
        new[] { ProductionFolders.Horizontal, ProductionFolders.Vertical }
            .Select(f => Path.Combine(workFolder, f, "anterior"))
            .Where(Directory.Exists)
            .Sum(d => Directory.GetDirectories(d).Count(x => DatedFolder().IsMatch(Path.GetFileName(x))));

    private static string Text(JsonObject r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("RELATÓRIO DE PRODUÇÃO — BAST");
        sb.AppendLine();
        sb.AppendLine($"Original: {r["original"]!["arquivo"]} ({TimeSpan.FromSeconds(r["original"]!["duracao_s"]!.GetValue<double>()):h\\:mm\\:ss})");
        sb.AppendLine($"Título: {r["titulo"]}");
        sb.AppendLine($"Horizontal: {r["horizontal"]}  |  Verticais: {r["verticais"]}  |  Aprovados na revisão: {r["aprovados"]}");
        sb.AppendLine();
        sb.AppendLine("ARQUIVOS");
        foreach (var f in r["arquivos"]!.AsArray())
        {
            var cut = f!["inicio_s"] is null ? "" : $"  corte {f["inicio_s"]}–{f["fim_s"]} s, nota {f["nota"]}, {f["categoria"]}";
            sb.AppendLine($"- [{f["status"]}] {f["arquivo"]}{cut}");
            if (f["titulo"] is not null) sb.AppendLine($"    título: {f["titulo"]}");
        }

        void Section(string title, string key)
        {
            sb.AppendLine();
            sb.AppendLine(title);
            var items = r[key]!.AsArray();
            if (items.Count == 0) sb.AppendLine("- nenhum");
            foreach (var i in items) sb.AppendLine($"- {i}");
        }

        Section("PROBLEMAS ENCONTRADOS", "problemas_encontrados");
        Section("PROBLEMAS CORRIGIDOS", "problemas_corrigidos");
        Section("PROBLEMAS PENDENTES", "problemas_pendentes");
        sb.AppendLine();
        sb.AppendLine($"Pasta: {r["pasta"]}");
        return sb.ToString();
    }

    [GeneratedRegex(@"^(\d{2}) - ")]
    private static partial Regex VerticalPrefix();

    [GeneratedRegex(@"^\d{8}-\d{6}")]
    private static partial Regex DatedFolder();
}
