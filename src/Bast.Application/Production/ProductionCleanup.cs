using System.Globalization;
using Bast.Domain;

namespace Bast.Application.Production;

/// <summary>
/// Limpeza depois da liberação: quando um job aprovado é liberado (os vídeos já foram COPIADOS para as pastas de
/// envio), a gravação original de 00 - GRAVACOES e a pasta de trabalho do job (edição, análise, renders) não são mais
/// necessárias. Nada é apagado na hora: a gravação vai para "BAST LIXEIRA" na pasta do BAST e a pasta de trabalho para
/// "BAST LIXEIRA" no disco de trabalho (sempre no mesmo disco: mover é instantâneo, mesmo com gravações de 40 GB), e só
/// são apagadas de vez depois de
/// <see cref="BastOptions.ProductionTrashDays"/> dias. Até lá dá para recuperar tirando da pasta.
/// </summary>
/// <remarks>
/// A Lixeira do Windows não serve aqui: o serviço roda como LocalSystem (a lixeira dele não aparece para o usuário) e
/// gravações maiores que o limite da lixeira seriam apagadas de vez. Só sai o que está dentro de 00 - GRAVACOES e
/// dentro do disco de trabalho da produção; qualquer outro caminho é ignorado.
/// </remarks>
public sealed class ProductionCleanup(Workspace workspace, BastOptions options, TimeProvider time)
{
    public const string TrashFolder = "BAST LIXEIRA";
    private const string StampFormat = "yyyyMMdd-HHmmss";

    private DateTime _lastPurge = DateTime.MinValue;

    public bool Enabled => options.ProductionTrashDays > 0;

    public int Days => options.ProductionTrashDays;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Move a gravação e a pasta de trabalho do job para a lixeira do disco. Devolve o que foi movido.</summary>
    public IReadOnlyList<string> MoveToTrash(ProductionJob job, out IReadOnlyList<string> problems)
    {
        var moved = new List<string>();
        var issues = new List<string>();
        problems = issues;
        if (!Enabled) return moved;

        var recordings = workspace.PathOf(WorkspaceFolder.Recordings);
        if (Inside(job.SourcePath, recordings) && File.Exists(job.SourcePath))
        {
            Try(job.SourcePath, Path.Combine(workspace.Root, TrashFolder), isFile: true, moved, issues);
        }

        var work = options.ProductionWorkFolder;
        if (job.WorkFolder is { } folder && !string.IsNullOrWhiteSpace(work) && Inside(folder, work)
            && !Same(folder, Path.Combine(work, ReviewFolder.FolderName)) && !Same(folder, Path.Combine(work, TrashFolder))
            && Directory.Exists(folder))
        {
            Try(folder, Path.Combine(work, TrashFolder), isFile: false, moved, issues);
        }

        return moved;
    }

    /// <summary>Apaga de vez o que está na lixeira há mais de <see cref="BastOptions.ProductionTrashDays"/> dias (no máximo uma vez por hora).</summary>
    public int Purge(bool force = false)
    {
        if (!Enabled) return 0;
        var now = Now;
        if (!force && now - _lastPurge < TimeSpan.FromHours(1)) return 0;
        _lastPurge = now;

        var limit = now - TimeSpan.FromDays(options.ProductionTrashDays);
        var removed = 0;
        foreach (var trash in TrashFolders().Where(Directory.Exists))
        {
            foreach (var entry in new DirectoryInfo(trash).EnumerateFileSystemInfos())
            {
                var stamp = entry.Name.Split(' ')[0];
                if (!DateTime.TryParseExact(stamp, StampFormat, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) || at > limit)
                {
                    continue;
                }

                try
                {
                    if (entry is DirectoryInfo dir) dir.Delete(recursive: true);
                    else entry.Delete();
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Em uso ou sem permissão: tenta de novo na próxima hora.
                }
            }
        }

        return removed;
    }

    /// <summary>Lixeiras: a da pasta do BAST (mesmo disco das gravações) e a do disco de trabalho.</summary>
    public IEnumerable<string> TrashFolders()
    {
        yield return Path.Combine(workspace.Root, TrashFolder);
        if (!string.IsNullOrWhiteSpace(options.ProductionWorkFolder)) yield return Path.Combine(options.ProductionWorkFolder, TrashFolder);
    }

    private void Try(string path, string trash, bool isFile, List<string> moved, List<string> issues)
    {
        try
        {
            Directory.CreateDirectory(trash);
            var name = $"{Now.ToString(StampFormat, CultureInfo.InvariantCulture)} {Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar))}";
            var target = Path.Combine(trash, name);
            for (var n = 2; File.Exists(target) || Directory.Exists(target); n++) target = Path.Combine(trash, $"{name} ({n})");
            if (isFile) File.Move(path, target);
            else Directory.Move(path, target);
            moved.Add(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add($"{Path.GetFileName(path)}: {ex.Message}");
        }
    }

    private static bool Inside(string path, string folder)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(folder)) return false;
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Same(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
}
