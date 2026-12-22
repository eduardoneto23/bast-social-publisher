using System.Text.Json;
using System.Text.Json.Nodes;
using Bast.Domain;

namespace Bast.Application.Production;

/// <summary>
/// Etapa 7b: revisão visual independente dos arquivos finais, feita pelo Claude a partir das folhas de quadros dos
/// arquivos renderizados (não do plano): webcam vazia ou com outra pessoa, cenas sensíveis, legendas, enquadramento,
/// HUD cortado, gancho e payoff. Ele grava "6 - relatorio\qa-visual.json" com um status por arquivo (APROVADO,
/// REVISAO, REPROVADO) e, se der para corrigir ajustando o plano de edição, pede para refazer a edição (no máximo
/// 2 rodadas; a versão anterior é guardada em "anterior"). Qualquer arquivo em REVISAO ou REPROVADO para o job em
/// revisão humana.
/// </summary>
public sealed class VisualQaStep(BastOptions? options = null) : IExternalStep
{
    public const string StepName = "qa-visual";
    public const string ReportFile = "qa-visual.json";
    public const int MaxRedoRounds = 2;
    public static readonly string[] Statuses = ["APROVADO", "REVISAO", "REPROVADO"];
    public static readonly string[] RedoableSteps = [HorizontalEditStep.StepName, VerticalEditStep.StepName];

    public string Name => StepName;
    public string Title => "Revisão visual independente dos arquivos finais";
    public ProductionStatus Status => ProductionStatus.QualityCheck;

    public string WaitingText =>
        "Aguardando a revisão visual dos arquivos finais pelo Claude (tarefa \"BAST – Produção\", com o app do Claude aberto).";

    public Task<string> RunAsync(StepContext context, CancellationToken ct) =>
        throw new InvalidOperationException("A revisão visual é feita pelo Claude e entregue pela API; o executor não a roda.");

    public async Task<ExternalStepCheck> CheckAsync(StepContext context, CancellationToken ct)
    {
        var path = Path.Combine(context.WorkFolder, ProductionFolders.Report, ReportFile);
        if (!File.Exists(path)) return new([$"{ReportFile} não encontrado em 6 - relatorio."], "");
        JsonNode? report;
        try { report = JsonNode.Parse(await File.ReadAllTextAsync(path, ct)); }
        catch (JsonException ex) { return new([$"{ReportFile} inválido: {ex.Message}"], ""); }

        var problems = new List<string>();
        var finals = TechnicalQaStep.FinalFiles(context.WorkFolder)
            .Select(f => Path.GetRelativePath(context.WorkFolder, f.Path).Replace('\\', '/')).ToList();
        var reviewed = (report?["arquivos"] as JsonArray ?? []).ToList();
        var verdicts = new Dictionary<string, (string Status, string Notes)>(StringComparer.OrdinalIgnoreCase);
        var reuseOn = options?.ProductionEconomyQaReuse == true;
        var previous = reuseOn ? QaReuse.Load(context.WorkFolder) : null;
        var rejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // já tem um problema próprio; sem "falta o veredito" repetido
        foreach (var item in reviewed)
        {
            var file = (item?["arquivo"]?.ToString() ?? "").Replace('\\', '/');
            var status = (item?["status"]?.ToString() ?? "").ToUpperInvariant();
            if (!Statuses.Contains(status)) { problems.Add($"\"{file}\": status deve ser APROVADO, REVISAO ou REPROVADO."); continue; }
            // Parecer reaproveitado (correção): só para arquivo idêntico, mesmos critérios e mesmas dependências do plano.
            if (item?["reaproveitado"]?.GetValue<bool>() == true)
            {
                var full = Path.Combine(context.WorkFolder, file.Replace('/', Path.DirectorySeparatorChar));
                var why = !reuseOn ? "o reaproveitamento do parecer está desligado (Bast:ProductionEconomyQaReuse)"
                    : !File.Exists(full) ? "arquivo não encontrado"
                    : QaReuse.WhyNot(previous, context.WorkFolder, file, await QaReuse.Sha256Async(full, ct));
                if (why is not null)
                {
                    problems.Add($"\"{file}\": parecer não pode ser reaproveitado ({why}); revise o arquivo.");
                    rejected.Add(file);
                    continue;
                }
            }

            var notes = string.Join(" ", (item?["problemas"] as JsonArray ?? []).Select(p => $"{p?["t"]} s: {p?["descricao"]}"));
            verdicts[file] = (status, notes);
        }

        foreach (var final in finals.Where(f => !verdicts.ContainsKey(f) && !rejected.Contains(f))) problems.Add($"Falta o veredito de {final}.");

        var redo = new List<string>();
        foreach (var item in report?["refazer"] as JsonArray ?? [])
        {
            var step = item?["etapa"]?.ToString() ?? "";
            if (!RedoableSteps.Contains(step)) problems.Add($"refazer: etapa \"{step}\" não pode ser refeita (use edicao-horizontal ou edicao-vertical).");
            else if (string.IsNullOrWhiteSpace(item?["ajuste"]?.ToString())) problems.Add($"refazer {step}: descreva o ajuste feito no plano de edição.");
            else redo.Add(step);
        }

        var summary = string.Join("; ", verdicts.Select(v => $"{Path.GetFileName(v.Key)} {v.Value.Status}")) +
                      (redo.Count > 0 ? $"; refazer: {string.Join(", ", redo.Distinct())}" : "");
        if (reuseOn && problems.Count == 0)
        {
            // Guarda o SHA-256 de cada arquivo revisto: base do reaproveitamento numa próxima correção.
            var hashes = new Dictionary<string, (string Sha, string Status)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (file, verdict) in verdicts)
            {
                var full = Path.Combine(context.WorkFolder, file.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full)) hashes[file] = (await QaReuse.Sha256Async(full, ct), verdict.Status);
            }

            await QaReuse.SaveAsync(context.WorkFolder, hashes, ct);
        }

        if (problems.Count > 0 || redo.Count > 0) return new(problems, summary) { Redo = redo.Distinct().ToList() };

        var bad = verdicts.Where(v => v.Value.Status != "APROVADO").ToList();
        var review = bad.Count == 0 ? null
            : "Revisão visual: " + string.Join(" ", bad.Select(b => $"{Path.GetFileName(b.Key)} {b.Value.Status}{(b.Value.Notes.Length > 0 ? " (" + b.Value.Notes + ")" : "")}."));
        return new(problems, summary, review);
    }

    /// <summary>
    /// Guarda em "anterior" os arquivos da edição a refazer (o render pula o que já existe), com a data no nome.
    /// Nada é apagado.
    /// </summary>
    public static int ArchiveOutputs(string workFolder, string step)
    {
        var folder = Path.Combine(workFolder, step == HorizontalEditStep.StepName ? ProductionFolders.Horizontal : ProductionFolders.Vertical);
        if (!Directory.Exists(folder)) return 0;
        var stamp = Path.Combine(folder, "anterior", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        var previous = stamp;
        for (var n = 2; Directory.Exists(previous); n++) previous = $"{stamp} ({n})";
        var moved = 0;
        foreach (var file in Directory.GetFiles(folder))
        {
            Directory.CreateDirectory(previous);
            File.Move(file, Path.Combine(previous, Path.GetFileName(file)));
            moved++;
        }

        return moved;
    }
}
