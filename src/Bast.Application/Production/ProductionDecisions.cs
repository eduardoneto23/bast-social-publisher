using System.Text.Json;
using System.Text.Json.Nodes;
using Bast.Application.Persistence;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;

namespace Bast.Application.Production;

/// <summary>
/// Decisões do usuário sobre um job pronto: APROVAR, REPROVAR, REPROCESSAR, REVISAR MANUALMENTE e LIBERAR PARA
/// PUBLICAÇÃO. Produzido, aprovado, liberado e publicado são estados distintos: aprovar não publica; só a
/// liberação coloca os arquivos APROVADOS nas pastas de envio (cópias; a pasta de trabalho fica como está). Com o
/// interruptor "Publicar automaticamente o que for APROVADO" ligado, um job sem nenhuma pendência é aprovado e
/// liberado sozinho; com qualquer alerta, espera a decisão.
/// </summary>
public sealed class ProductionDecisions(IDbContextFactory<BastDbContext> factory, Workspace workspace, TimeProvider time,
    ProductionCleanup? cleanup = null)
{
    public static readonly string[] ReprocessableSteps =
        [SelectionStep.StepName, HorizontalEditStep.StepName, VerticalEditStep.StepName, ThumbnailStep.StepName];

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<(CommandResult Result, string Message)> ApproveAsync(Guid id, CancellationToken ct) =>
        await ChangeAsync(id, async (db, job) =>
        {
            if (job.Status != ProductionStatus.WaitingApproval) return (CommandResult.NotAllowed, "Só um job aguardando aprovação pode ser aprovado.");
            if (await ApprovedFilesAsync(job, ct) is { Count: 0 }) return (CommandResult.NotAllowed, "Nenhum arquivo APROVADO na revisão: reprocesse ou reprove.");
            job.Status = ProductionStatus.Approved;
            job.ApprovedAtUtc = Now;
            job.CurrentStep = "Aprovado: aguardando liberação para publicação";
            return (CommandResult.Done, "Aprovado. Nada foi publicado: clique em Liberar para publicação quando quiser.");
        }, "aprovacao", "Aprovado pelo usuário.", ct);

    public async Task<(CommandResult Result, string Message)> RejectAsync(Guid id, string? reason, CancellationToken ct) =>
        await ChangeAsync(id, (_, job) =>
        {
            if (job.Status is not (ProductionStatus.WaitingApproval or ProductionStatus.Approved or ProductionStatus.NeedsHumanReview))
            {
                return Task.FromResult((CommandResult.NotAllowed, "Só um job pronto, aprovado ou em revisão pode ser reprovado."));
            }

            job.Status = ProductionStatus.Rejected;
            job.CompletedAtUtc = Now;
            job.CurrentStep = "Reprovado pelo usuário" + Reason(reason);
            return Task.FromResult((CommandResult.Done, "Reprovado. Nada será publicado; os arquivos continuam na pasta de trabalho."));
        }, "aprovacao", "Reprovado pelo usuário" + Reason(reason) + ". Nada foi apagado.", ct);

    public async Task<(CommandResult Result, string Message)> ManualReviewAsync(Guid id, string? reason, CancellationToken ct) =>
        await ChangeAsync(id, (_, job) =>
        {
            if (job.Status is not (ProductionStatus.WaitingApproval or ProductionStatus.Approved))
            {
                return Task.FromResult((CommandResult.NotAllowed, "Só um job pronto ou aprovado pode ir para revisão manual."));
            }

            job.Status = ProductionStatus.NeedsHumanReview;
            job.ApprovedAtUtc = null;
            job.CurrentStep = "Revisão manual pedida pelo usuário" + Reason(reason);
            return Task.FromResult((CommandResult.Done, "Em revisão manual: edite o que precisar e depois aprove, reprocesse ou reprove."));
        }, "aprovacao", "Revisão manual pedida pelo usuário" + Reason(reason) + ".", ct);

    /// <summary>
    /// Refaz o job a partir de uma etapa (seleção, edição horizontal, edição vertical ou thumbnail), com as revisões
    /// e o relatório depois dela. Os arquivos atuais dessas etapas vão para "anterior"; nada é apagado. O motivo
    /// chega ao Claude como a última recusa da etapa, quando ela é feita por ele.
    /// </summary>
    public async Task<(CommandResult Result, string Message)> ReprocessAsync(Guid id, string step, string? reason, CancellationToken ct)
    {
        if (!ReprocessableSteps.Contains(step)) return (CommandResult.NotAllowed, "Etapa inválida para reprocessar.");
        await using var db = await factory.CreateDbContextAsync(ct);
        var job = await db.ProductionJobs.Include(j => j.Steps).FirstOrDefaultAsync(j => j.Id == id, ct);
        if (job is null) return (CommandResult.NotFound, "Job não encontrado.");
        if (job.Status is not (ProductionStatus.WaitingApproval or ProductionStatus.Approved or ProductionStatus.NeedsHumanReview
            or ProductionStatus.Rejected or ProductionStatus.Failed))
        {
            return (CommandResult.NotAllowed, "Este job não pode ser reprocessado agora (já liberado, em andamento ou cancelado).");
        }

        if (job.WorkFolder is null || job.Steps.FirstOrDefault(s => s.Name == step) is not { } from)
        {
            return (CommandResult.NotAllowed, "O job ainda não chegou nesta etapa.");
        }

        // Seleção: tudo depois dela é refeito. Uma edição ou a thumbnail: só ela, as revisões e o relatório.
        var reset = job.Steps.Where(s => s.Order >= from.Order && (step == SelectionStep.StepName || s.Name == step
            || s.Name is TechnicalQaStep.StepName or VisualQaStep.StepName or ApprovalStep.StepName)).ToList();
        var moved = 0;
        foreach (var s in reset)
        {
            moved += s.Name switch
            {
                HorizontalEditStep.StepName or VerticalEditStep.StepName => VisualQaStep.ArchiveOutputs(job.WorkFolder, s.Name),
                ThumbnailStep.StepName => ArchiveFiles(Path.Combine(job.WorkFolder, ProductionFolders.Thumbnails)),
                _ => 0,
            };
            s.State = s.Name == step || s.Order > from.Order ? ProductionStepState.Pending : s.State;
            s.Output = null;
            s.StartedAtUtc = null;
            s.FinishedAtUtc = null;
            s.Error = null;
        }

        if (step == SelectionStep.StepName && File.Exists(SelectionStep.PlanPath(job.WorkFolder)))
        {
            var keep = Path.Combine(job.WorkFolder, ProductionFolders.Analysis, "anterior");
            Directory.CreateDirectory(keep);
            File.Copy(SelectionStep.PlanPath(job.WorkFolder), Path.Combine(keep, $"plano_edicao {DateTime.Now:yyyyMMdd-HHmmss}.json"), overwrite: true);
        }

        if (step is SelectionStep.StepName or ThumbnailStep.StepName)
        {
            from.Error = "Reprocessar a pedido do usuário" + Reason(reason) + ".";
        }

        var now = Now;
        job.Status = ProductionStatus.Queued;
        job.ApprovedAtUtc = null;
        job.CompletedAtUtc = null;
        job.LastError = null;
        job.Paused = false;
        job.Authorized = true;
        job.Progress = 0;
        job.CurrentStep = $"Reprocessando a partir de \"{step}\"" + Reason(reason);
        job.UpdatedAtUtc = now;
        ProductionJournal.Add(db, job.Id, now, ProductionLogLevel.Info, "aprovacao",
            $"Reprocessar a partir de {step}{Reason(reason)}; {moved} arquivo(s) guardados em \"anterior\".");
        await db.SaveChangesAsync(ct);
        return (CommandResult.Done, $"Reprocessando a partir de {step}. A versão anterior ficou em \"anterior\".");
    }

    /// <summary>
    /// LIBERAR PARA PUBLICAÇÃO: copia cada arquivo APROVADO (menos os excluídos) para a pasta de envio certa — o
    /// horizontal em 01 - ENVIAR YOUTUBE com legenda.txt e thumbnail.png, cada vertical em 01 - ENVIAR VERTICAL com
    /// legenda.txt. A pasta é montada fora e movida pronta (a importação nunca pega uma pasta pela metade).
    /// </summary>
    public async Task<(CommandResult Result, string Message)> ReleaseAsync(Guid id, IReadOnlyCollection<string>? exclude, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var job = await db.ProductionJobs.FirstOrDefaultAsync(j => j.Id == id, ct);
        if (job is null) return (CommandResult.NotFound, "Job não encontrado.");
        if (job.Status != ProductionStatus.Approved) return (CommandResult.NotAllowed, "Só um job aprovado pode ser liberado para publicação.");
        var (result, message) = await ReleaseFilesAsync(db, job, exclude ?? [], "Liberado pelo usuário", ct);
        await db.SaveChangesAsync(ct);
        return (result, message);
    }

    private async Task<(CommandResult, string)> ReleaseFilesAsync(BastDbContext db, ProductionJob job, IReadOnlyCollection<string> exclude, string who, CancellationToken ct)
    {
        var files = (await ApprovedFilesAsync(job, ct))
            .Where(f => !exclude.Contains(f["arquivo"]!.ToString(), StringComparer.OrdinalIgnoreCase)).ToList();
        if (files.Count == 0) return (CommandResult.NotAllowed, "Nenhum arquivo APROVADO selecionado para liberar.");

        var work = job.WorkFolder!;
        var problems = new List<string>();
        var plan = new List<(JsonObject File, string Source, string Caption, string? Thumbnail, WorkspaceFolder Target)>();
        foreach (var f in files)
        {
            var source = Path.Combine(work, f["arquivo"]!.ToString());
            var caption = Path.ChangeExtension(source, ".txt");
            var horizontal = f["tipo"]!.ToString() == "horizontal";
            var thumbnail = horizontal ? Path.Combine(work, ProductionFolders.Thumbnails, "thumbnail.png") : null;
            if (!File.Exists(source)) problems.Add($"{Path.GetFileName(source)} não encontrado.");
            else if (!File.Exists(caption)) problems.Add($"{Path.GetFileName(caption)} (título e descrição) não encontrado.");
            else if (thumbnail is not null && !File.Exists(thumbnail)) problems.Add("thumbnail.png não encontrada (o horizontal precisa dela).");
            else plan.Add((f, source, caption, thumbnail, horizontal ? WorkspaceFolder.YouTubeInbox : WorkspaceFolder.Inbox));
        }

        if (problems.Count > 0) return (CommandResult.NotAllowed, "Nada foi liberado: " + string.Join(" ", problems));

        var staging = Path.Combine(workspace.SystemPath, "producao-liberacao", job.Id.ToString("N"));
        var released = new List<string>();
        foreach (var (_, source, caption, thumbnail, target) in plan)
        {
            var name = FolderName(source);
            var stage = Path.Combine(staging, name);
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); // sobra de uma liberação interrompida
            Directory.CreateDirectory(stage);
            File.Copy(source, Path.Combine(stage, Path.GetFileName(source)));
            File.Copy(caption, Path.Combine(stage, "legenda.txt"));
            if (thumbnail is not null) File.Copy(thumbnail, Path.Combine(stage, "thumbnail.png"));

            var inbox = workspace.PathOf(target);
            Directory.CreateDirectory(inbox);
            var destination = Path.Combine(inbox, name);
            for (var n = 2; Directory.Exists(destination); n++) destination = Path.Combine(inbox, $"{name} ({n})");
            Directory.Move(stage, destination);
            released.Add(Path.GetFileName(destination));
        }

        if (Directory.Exists(staging) && !Directory.EnumerateFileSystemEntries(staging).Any()) Directory.Delete(staging);

        var now = Now;
        job.Status = ProductionStatus.ReadyToPublish;
        job.ReleasedAtUtc = now;
        job.ReleasedFolders = string.Join('\n', released);
        job.CurrentStep = $"Liberado: {released.Count} vídeo(s) na fila de publicação";
        job.UpdatedAtUtc = now;
        await File.WriteAllTextAsync(Path.Combine(work, ProductionFolders.Report, "liberacao.json"), new JsonObject
        {
            ["liberado_em_utc"] = now,
            ["por"] = who,
            ["pastas"] = new JsonArray(released.Select(r => (JsonNode)r).ToArray()),
            ["excluidos"] = new JsonArray(exclude.Select(e => (JsonNode)e).ToArray()),
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
        ProductionJournal.Add(db, job.Id, now, ProductionLogLevel.Info, "liberacao", $"{who}: {string.Join(", ", released)}.");

        // Os vídeos já estão copiados nas pastas de envio: gravação e pasta de trabalho vão para a lixeira do disco.
        var cleaned = "";
        if (cleanup?.Enabled == true)
        {
            var moved = cleanup.MoveToTrash(job, out var issues);
            if (moved.Count > 0)
            {
                ProductionJournal.Add(db, job.Id, now, ProductionLogLevel.Info, "limpeza",
                    $"Gravação e arquivos de edição movidos para a lixeira (apagados de vez em {cleanup.Days} dias): {string.Join(", ", moved.Select(Path.GetFileName))}.");
                cleaned = " A gravação e os arquivos de edição foram para a BAST LIXEIRA.";
            }

            if (issues.Count > 0)
            {
                ProductionJournal.Add(db, job.Id, now, ProductionLogLevel.Warning, "limpeza", "Não foi possível mover para a lixeira: " + string.Join("; ", issues));
            }
        }

        return (CommandResult.Done, $"Liberado: {released.Count} vídeo(s) nas pastas de envio; a agenda publica nos próximos horários.{cleaned}");
    }

    /// <summary>
    /// Publicação automática do que for APROVADO (interruptor da Agenda, desligado por padrão): só jobs cujo
    /// relatório não tem nenhuma pendência e todos os arquivos APROVADOS.
    /// </summary>
    public async Task<int> AutoReleaseAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var settings = await db.ScheduleSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        if (settings?.AutoPublishApproved != true) return 0;
        var control = await db.ProductionControl.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
        if (control?.Stopped == true) return 0;

        var released = 0;
        foreach (var job in await db.ProductionJobs.Where(j => j.Status == ProductionStatus.WaitingApproval && j.WorkFolder != null).ToListAsync(ct))
        {
            var report = await ApprovalStep.ReadReportAsync(job.WorkFolder!, ct);
            if (report?["liberavel_automatico"]?.GetValue<bool>() != true) continue;
            job.Status = ProductionStatus.Approved;
            job.ApprovedAtUtc = Now;
            ProductionJournal.Add(db, job.Id, Now, ProductionLogLevel.Info, "aprovacao", "Aprovado automaticamente: todos os arquivos APROVADOS e nenhuma pendência.");
            var (result, message) = await ReleaseFilesAsync(db, job, [], "Liberado automaticamente (Publicar automaticamente o que for APROVADO)", ct);
            if (result != CommandResult.Done)
            {
                job.Status = ProductionStatus.WaitingApproval;
                job.ApprovedAtUtc = null;
                job.CurrentStep = "Liberação automática não foi possível: " + message;
                ProductionJournal.Add(db, job.Id, Now, ProductionLogLevel.Warning, "liberacao", job.CurrentStep);
            }
            else released++;

            await db.SaveChangesAsync(ct);
        }

        return released;
    }

    /// <summary>Acompanha os vídeos liberados na fila: publicando enquanto algum sai, publicado quando todos saíram.</summary>
    public async Task SyncPublishedAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var jobs = await db.ProductionJobs
            .Where(j => (j.Status == ProductionStatus.ReadyToPublish || j.Status == ProductionStatus.Publishing) && j.ReleasedFolders != null)
            .ToListAsync(ct);
        foreach (var job in jobs)
        {
            var names = job.ReleasedFolders!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var videos = await db.Videos.AsNoTracking().Where(v => names.Contains(v.FolderName)).Select(v => v.State).ToListAsync(ct);
            if (videos.Count == 0) continue;
            var now = Now;
            if (videos.Count == names.Length && videos.All(s => s is VideoState.Published or VideoState.Archived))
            {
                job.Status = ProductionStatus.Published;
                job.CompletedAtUtc = now;
                job.CurrentStep = $"Publicado: {names.Length} vídeo(s)";
                ProductionJournal.Add(db, job.Id, now, ProductionLogLevel.Info, "publicacao", job.CurrentStep);
            }
            else if (job.Status == ProductionStatus.ReadyToPublish && videos.Any(s => s is VideoState.Publishing or VideoState.Published))
            {
                job.Status = ProductionStatus.Publishing;
                job.CurrentStep = $"Publicando: {videos.Count(s => s == VideoState.Published)} de {names.Length} vídeo(s) publicados";
            }
            else continue;

            job.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>Arquivos do relatório final com status APROVADO.</summary>
    private static async Task<List<JsonObject>> ApprovedFilesAsync(ProductionJob job, CancellationToken ct)
    {
        if (job.WorkFolder is null) return [];
        var report = await ApprovalStep.ReadReportAsync(job.WorkFolder, ct);
        return (report?["arquivos"] as JsonArray ?? []).OfType<JsonObject>().Where(f => f["status"]?.ToString() == "APROVADO").ToList();
    }

    /// <summary>Nome da pasta de envio: o nome do arquivo sem " - horizontal"/" - vertical".</summary>
    public static string FolderName(string videoPath)
    {
        var name = Path.GetFileNameWithoutExtension(videoPath);
        foreach (var suffix in new[] { " - horizontal", " - vertical" })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) name = name[..^suffix.Length];
        }

        return string.Concat(name.Split(Path.GetInvalidFileNameChars())).Trim();
    }

    private static int ArchiveFiles(string folder)
    {
        if (!Directory.Exists(folder)) return 0;
        var files = Directory.GetFiles(folder);
        if (files.Length == 0) return 0;
        var stamp = Path.Combine(folder, "anterior", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        var target = stamp;
        for (var n = 2; Directory.Exists(target); n++) target = $"{stamp} ({n})";
        Directory.CreateDirectory(target);
        foreach (var file in files) File.Move(file, Path.Combine(target, Path.GetFileName(file)));
        return files.Length;
    }

    private static string Reason(string? reason) => string.IsNullOrWhiteSpace(reason) ? "" : $": {reason.Trim()}";

    private async Task<(CommandResult Result, string Message)> ChangeAsync(Guid id, Func<BastDbContext, ProductionJob, Task<(CommandResult, string)>> change,
        string step, string logMessage, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var job = await db.ProductionJobs.FirstOrDefaultAsync(j => j.Id == id, ct);
        if (job is null) return (CommandResult.NotFound, "Job não encontrado.");
        var (result, message) = await change(db, job);
        if (result == CommandResult.Done)
        {
            job.UpdatedAtUtc = Now;
            ProductionJournal.Add(db, job.Id, Now, ProductionLogLevel.Info, step, logMessage);
            await db.SaveChangesAsync(ct);
        }

        return (result, message);
    }
}
