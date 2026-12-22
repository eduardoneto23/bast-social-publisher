using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bast.Application.Production;

/// <summary>
/// Fluxo econômico da edição: o Claude devolve só as decisões editoriais (decisoes_edicao.json, com referências a IDs de
/// segmento/palavra/candidato do pacote) e o plano_edicao.json completo é montado localmente por pacote_edicao.py, no
/// mesmo formato de sempre. Um campo que não fecha volta como "campo: motivo", para uma correção curta.
/// </summary>
public static class EditPackage
{
    public const string Folder = "pacote";
    public const string TextFile = "pacote.md";
    public const string DecisionsFile = "decisoes_edicao.json";

    /// <summary>Precisa completar: há decisões e o plano não existe ou é mais antigo que elas.</summary>
    public static bool NeedsCompletion(string analysisDir)
    {
        var decisions = new FileInfo(Path.Combine(analysisDir, DecisionsFile));
        if (!decisions.Exists) return false;
        var plan = new FileInfo(Path.Combine(analysisDir, SelectionStep.PlanFile));
        return !plan.Exists || plan.LastWriteTimeUtc < decisions.LastWriteTimeUtc;
    }

    /// <summary>Monta o plano a partir das decisões. Devolve os problemas (vazio = plano gravado).</summary>
    public static async Task<IReadOnlyList<string>> CompleteAsync(IProductionTools tools, string analysisDir, CancellationToken ct)
    {
        if (tools.Python is null) return ["O ambiente Python da produção não está instalado para completar o plano (decisoes_edicao.json)."];
        var result = await tools.RunScriptAsync("pacote_edicao.py", ["completar", analysisDir], ct);
        if (result.Ok) return [];
        var line = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        try
        {
            if (JsonNode.Parse(line)?["erros"] is JsonArray errors && errors.Count > 0)
            {
                return errors.Select(e => $"{DecisionsFile} → {e?["campo"]}: {e?["motivo"]}").ToList();
            }
        }
        catch (JsonException)
        {
        }

        return [$"Falha ao completar o plano a partir de {DecisionsFile}: {result.ErrorSummary}"];
    }
}

/// <summary>
/// Deduplicação das chamadas ao Claude por job, etapa e versão de entrada: só a primeira consulta que pega o trabalho
/// abre uma sessão do modelo, mesmo quando duas chegam juntas (o arquivo da reserva é criado com CreateNew, atômico no
/// disco). Uma reserva vence depois de <see cref="Expiry"/> (sessão que caiu no meio) e a versão muda a cada entrega
/// recusada, liberando a correção.
/// </summary>
public static class ProductionClaims
{
    public static readonly TimeSpan Expiry = TimeSpan.FromHours(2);

    public static string Version(string step, int attempts, string? lastError) =>
        $"{step}-{attempts}-{Hash(lastError ?? "")[..8]}";

    public static string PathOf(string workFolder, string step, string version) =>
        System.IO.Path.Combine(workFolder, "temp", "claims", $"{step}.{version}.claim");

    /// <summary>Reserva o trabalho. Falso = outra consulta já reservou esta versão (e a reserva ainda vale).</summary>
    public static bool TryClaim(string workFolder, string step, string version, string owner, DateTime nowUtc, out string? holder)
    {
        var path = PathOf(workFolder, step, version);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { owner, atUtc = nowUtc })));
                holder = null;
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                var info = new FileInfo(path);
                holder = SafeRead(path);
                if (nowUtc - info.LastWriteTimeUtc < Expiry) return false;
                File.Delete(path); // reserva vencida: tenta de novo uma vez
            }
        }

        holder = SafeRead(path);
        return false;
    }

    private static string? SafeRead(string path)
    {
        try { return File.ReadAllText(path); }
        catch (IOException) { return null; }
    }

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}

/// <summary>
/// Reaproveitamento do parecer da revisão visual numa correção: um arquivo final idêntico (mesmo SHA-256) revisto com os
/// mesmos critérios e as mesmas dependências do plano (webcam oculta, voz abaixada, cenas sensíveis) pode manter o
/// veredito APROVADO anterior. Arquivo alterado, critério novo ou dependência mudada = revisão de novo.
/// </summary>
public static class QaReuse
{
    public const string CriteriaVersion = "qa-visual-v1";
    public const string HashesFile = "qa-visual.hashes.json";

    public static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    /// <summary>Hash das partes do plano que afetam todos os arquivos (mudou = tudo é revisto).</summary>
    public static string PlanDependencies(string workFolder)
    {
        var path = SelectionStep.PlanPath(workFolder);
        if (!File.Exists(path)) return "";
        try
        {
            var plan = JsonNode.Parse(File.ReadAllText(path));
            var deps = new JsonArray(plan?["webcam_oculta"]?.DeepClone(), plan?["voz_abaixar"]?.DeepClone(), plan?["sensivel"]?.DeepClone(),
                plan?["webcam_area"]?.DeepClone());
            return ProductionClaims.Hash(deps.ToJsonString())[..16];
        }
        catch (JsonException)
        {
            return "";
        }
    }

    public static JsonObject? Load(string workFolder)
    {
        var path = Path.Combine(workFolder, ProductionFolders.Report, HashesFile);
        if (!File.Exists(path)) return null;
        try { return JsonNode.Parse(File.ReadAllText(path)) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public static async Task SaveAsync(string workFolder, IReadOnlyDictionary<string, (string Sha, string Status)> files, CancellationToken ct)
    {
        var node = new JsonObject
        {
            ["criterios"] = CriteriaVersion,
            ["dependencias"] = PlanDependencies(workFolder),
            ["arquivos"] = new JsonObject(files.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)new JsonObject { ["sha256"] = f.Value.Sha, ["status"] = f.Value.Status }))),
        };
        var path = Path.Combine(workFolder, ProductionFolders.Report, HashesFile);
        await File.WriteAllTextAsync(path + ".part", node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
        File.Move(path + ".part", path, overwrite: true);
    }

    /// <summary>Motivo pelo qual o parecer anterior NÃO pode ser reaproveitado, ou nulo se pode.</summary>
    public static string? WhyNot(JsonObject? previous, string workFolder, string relative, string sha)
    {
        if (previous is null) return "não há parecer anterior gravado";
        if (previous["criterios"]?.ToString() != CriteriaVersion) return "os critérios da revisão mudaram";
        if (previous["dependencias"]?.ToString() != PlanDependencies(workFolder)) return "webcam oculta, voz abaixada ou cenas sensíveis mudaram no plano";
        var entry = previous["arquivos"]?[relative];
        if (entry is null) return "o arquivo não tinha parecer anterior";
        if (entry["status"]?.ToString() != "APROVADO") return "o parecer anterior não era APROVADO";
        return entry["sha256"]?.ToString() == sha ? null : "o arquivo mudou desde o parecer anterior";
    }
}
