using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bast.Application.Persistence;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;

namespace Bast.Application.Production;

/// <summary>
/// Pasta de revisão: todo arquivo APROVADO de um job pronto (aguardando a decisão) aparece em
/// "&lt;disco de trabalho&gt;\_REVISAO\Horizontais" ou "\Verticais", com o título como nome. São links do arquivo da pasta de
/// trabalho (não ocupam espaço; apagar um deles não apaga o original). O usuário assiste, apaga o que não quer e conclui a
/// revisão: o que sobrou é aprovado e liberado para as pastas de envio (com legenda e thumbnail); um job com todos os
/// arquivos apagados é reprovado. Um arquivo apagado nunca volta para a pasta.
/// </summary>
public sealed class ReviewFolder(IDbContextFactory<BastDbContext> factory, ProductionDecisions decisions, BastOptions options)
{
    public const string FolderName = "_REVISAO";
    public const string HorizontalFolder = "Horizontais";
    public const string VerticalFolder = "Verticais";
    public const string ManifestFile = "revisao.json";
    private const string ReadMe = "LEIA-ME.txt";

    private static readonly SemaphoreSlim Gate = new(1, 1);

    public string? Root => string.IsNullOrWhiteSpace(options.ProductionWorkFolder) ? null : Path.Combine(options.ProductionWorkFolder, FolderName);

    public sealed record Entry(string File, Guid Job, string Source, string Kind);

    public sealed record Status(string? Folder, int Horizontals, int Verticals, int Removed, int Jobs);

    /// <summary>Coloca na pasta os arquivos aprovados dos jobs prontos e tira os de jobs que já foram decididos.</summary>
    public async Task SyncAsync(CancellationToken ct)
    {
        if (Root is not { } root) return;
        await Gate.WaitAsync(ct);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var waiting = await db.ProductionJobs.AsNoTracking()
                .Where(j => j.Status == ProductionStatus.WaitingApproval && j.WorkFolder != null)
                .Select(j => new { j.Id, j.WorkFolder }).ToListAsync(ct);
            var manifest = Load(root);
            var changed = false;

            // Job decidido por outro caminho (painel, reprocessar): o link sai da pasta.
            var waitingIds = waiting.Select(j => j.Id).ToHashSet();
            foreach (var gone in manifest.Where(e => !waitingIds.Contains(e.Job)).ToList())
            {
                DeleteLink(root, gone);
                manifest.Remove(gone);
                changed = true;
            }

            foreach (var job in waiting)
            {
                var report = await ApprovalStep.ReadReportAsync(job.WorkFolder!, ct);
                foreach (var file in (report?["arquivos"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (file["status"]?.ToString() != "APROVADO") continue;
                    var source = file["arquivo"]!.ToString();
                    if (manifest.Any(e => e.Job == job.Id && SamePath(e.Source, source))) continue;
                    var original = Path.Combine(job.WorkFolder!, source);
                    if (!System.IO.File.Exists(original)) continue;

                    var kind = file["tipo"]?.ToString() == "horizontal" ? HorizontalFolder : VerticalFolder;
                    var folder = Path.Combine(root, kind);
                    Directory.CreateDirectory(folder);
                    var name = UniqueName(folder, manifest, kind, ProductionDecisions.FolderName(original) + Path.GetExtension(original));
                    Link(original, Path.Combine(folder, name));
                    manifest.Add(new Entry(name, job.Id, source, kind));
                    changed = true;
                }
            }

            if (changed || !System.IO.File.Exists(Path.Combine(root, ReadMe))) Save(root, manifest);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<Status> StatusAsync(bool sync, CancellationToken ct)
    {
        if (sync) await SyncAsync(ct);
        if (Root is not { } root) return new Status(null, 0, 0, 0, 0);
        var manifest = Load(root);
        var present = manifest.Where(e => System.IO.File.Exists(PathOf(root, e))).ToList();
        return new Status(root, present.Count(e => e.Kind == HorizontalFolder), present.Count(e => e.Kind == VerticalFolder),
            manifest.Count - present.Count, manifest.Select(e => e.Job).Distinct().Count());
    }

    /// <summary>
    /// Conclui a revisão: por job, o que continua na pasta é aprovado e liberado (o apagado fica de fora); um job com tudo
    /// apagado é reprovado. Os links liberados saem da pasta; nada da pasta de trabalho é apagado.
    /// </summary>
    public async Task<(CommandResult Result, string Message)> FinishAsync(CancellationToken ct)
    {
        await SyncAsync(ct);
        if (Root is not { } root) return (CommandResult.NotAllowed, "O disco de trabalho da produção não está configurado.");
        await Gate.WaitAsync(ct);
        try
        {
            var manifest = Load(root);
            if (manifest.Count == 0) return (CommandResult.NotAllowed, "A pasta de revisão está vazia: nada para concluir.");

            var released = 0;
            var rejected = 0;
            var problems = new List<string>();
            foreach (var group in manifest.GroupBy(e => e.Job).ToList())
            {
                var kept = group.Where(e => System.IO.File.Exists(PathOf(root, e))).ToList();
                var removed = group.Except(kept).Select(e => e.Source).ToList();
                (CommandResult Result, string Message) outcome;
                if (kept.Count == 0)
                {
                    outcome = await decisions.RejectAsync(group.Key, "todos os arquivos apagados na pasta de revisão", ct);
                    if (outcome.Result == CommandResult.Done) rejected++;
                }
                else
                {
                    outcome = await decisions.ApproveAsync(group.Key, ct);
                    if (outcome.Result == CommandResult.Done) outcome = await decisions.ReleaseAsync(group.Key, removed, ct);
                    if (outcome.Result == CommandResult.Done) released += kept.Count;
                }

                if (outcome.Result != CommandResult.Done)
                {
                    problems.Add($"{kept.FirstOrDefault()?.File ?? group.First().File}: {outcome.Message}");
                    continue;
                }

                foreach (var entry in group)
                {
                    DeleteLink(root, entry);
                    manifest.Remove(entry);
                }
            }

            Save(root, manifest);
            var message = $"Revisão concluída: {released} vídeo(s) liberado(s) para as pastas de envio" +
                          (rejected > 0 ? $", {rejected} job(s) reprovado(s)" : "") + ".";
            if (problems.Count > 0) message += " Não foi possível: " + string.Join(" ", problems);
            return (released + rejected > 0 ? CommandResult.Done : CommandResult.NotAllowed, message);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string PathOf(string root, Entry e) => Path.Combine(root, e.Kind, e.File);

    private static void DeleteLink(string root, Entry e)
    {
        var path = PathOf(root, e);
        if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static string UniqueName(string folder, List<Entry> manifest, string kind, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var candidate = name;
        for (var n = 2; System.IO.File.Exists(Path.Combine(folder, candidate))
                        || manifest.Any(e => e.Kind == kind && e.File.Equals(candidate, StringComparison.OrdinalIgnoreCase)); n++)
        {
            candidate = $"{stem} ({n}){ext}";
        }

        return candidate;
    }

    /// <summary>Link físico (mesmo disco: sem cópia, apagar o link não apaga o original); em outro disco, cópia.</summary>
    private static void Link(string original, string link)
    {
        if (OperatingSystem.IsWindows() && CreateHardLink(link, original, IntPtr.Zero)) return;
        System.IO.File.Copy(original, link);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static List<Entry> Load(string root)
    {
        var path = Path.Combine(root, ManifestFile);
        if (!System.IO.File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<Entry>>(System.IO.File.ReadAllText(path), Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void Save(string root, List<Entry> manifest)
    {
        Directory.CreateDirectory(Path.Combine(root, HorizontalFolder));
        Directory.CreateDirectory(Path.Combine(root, VerticalFolder));
        var tmp = Path.Combine(root, ManifestFile + ".tmp");
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(manifest, Json));
        System.IO.File.Move(tmp, Path.Combine(root, ManifestFile), overwrite: true);
        System.IO.File.WriteAllText(Path.Combine(root, ReadMe),
            "Pasta de revisão dos vídeos prontos.\r\n\r\n" +
            "1. Assista os vídeos em Horizontais e Verticais.\r\n" +
            "2. Apague os que você NÃO quer publicar (o original continua na pasta de trabalho).\r\n" +
            "3. No painel, em Produção > Revisão e aprovação, clique em \"Concluir revisão da pasta\".\r\n\r\n" +
            "O que sobrar é aprovado e vai para as pastas de envio com título, descrição e thumbnail; a agenda publica nos\r\n" +
            "próximos horários. Um vídeo cujos arquivos foram todos apagados é reprovado. Não renomeie os arquivos nem\r\n" +
            "mexa no revisao.json.\r\n");
    }
}
