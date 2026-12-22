using System.Text.Json.Nodes;
using Bast.Application.Production;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bast.Tests;

public class ApprovalTests
{
    private const string Recording = "2026-11-26 22-00-00.mp4";
    private const string Horizontal = "2 - horizontal/GTA 6 TESTE - horizontal.mp4";
    private const string Vertical = "3 - verticais/01 - GTA 6 VOOU - vertical.mp4";

    private sealed class Flow : IDisposable
    {
        public ProductionHarness H { get; } = new(new BlockingStep("analise-midia"));
        public ProductionRunner Runner { get; }
        public ProductionDecisions Decisions { get; }
        public Guid Id { get; private set; }
        public string Work => H.Job(Recording).WorkFolder!;

        public Flow()
        {
            var pipeline = new ProductionPipeline([new IntegrityStep(H.Env.Analyzer), new ApprovalStep()]);
            Runner = new ProductionRunner(H.Env.DbFactory, pipeline, H.Options, H.Disk, H.Env.Time, NullLogger<ProductionRunner>.Instance);
            Decisions = new ProductionDecisions(H.Env.DbFactory, H.Env.Workspace, H.Env.Time);
        }

        /// <summary>Job com tudo feito até a revisão visual, arquivos finais e relatórios de QA no disco.</summary>
        public async Task ReadyAsync(string verticalStatus = "APROVADO", string alerts = "[]")
        {
            var commands = new ProductionCommands(H.Env.DbFactory, Runner, new ProductionPipeline([]), H.Env.Time);
            H.Env.Analyzer.Handler = _ => Bast.Application.Import.VideoAnalysisResult.Ok(new Bast.Application.Import.VideoAnalysis(698, 1920, 1080, "hevc", "aac", 60, null, "mp4", 4));
            H.Record(Recording);
            await H.ScanUntilStableAsync();
            Id = H.Job(Recording).Id;
            await commands.AuthorizeAsync(Id, default);
            await Runner.RunCycleAsync(default); // integridade
            using (var db = H.Env.DbFactory.CreateDbContext())
            {
                foreach (var s in db.ProductionSteps.Where(s => s.JobId == Id && s.Name != ApprovalStep.StepName)) s.State = ProductionStepState.Done;
                db.SaveChanges();
            }

            var w = Work;
            foreach (var sub in ProductionFolders.All) Directory.CreateDirectory(Path.Combine(w, sub));
            File.WriteAllText(Path.Combine(w, Horizontal), "mp4-h");
            File.WriteAllText(Path.Combine(w, "2 - horizontal/GTA 6 TESTE - horizontal.txt"), "GTA 6 – Teste\n\nDescrição.\n\n#gta6");
            File.WriteAllText(Path.Combine(w, Vertical), "mp4-v");
            File.WriteAllText(Path.Combine(w, "3 - verticais/01 - GTA 6 VOOU - vertical.txt"), "GTA 6 – Voou\n\nLegenda.\n\n#gta6");
            File.WriteAllText(Path.Combine(w, ProductionFolders.Thumbnails, "thumbnail.png"), "png");
            File.WriteAllText(SelectionStep.PlanPath(w), $$"""{ "titulo": "GTA 6 – Teste", "verticais": [ { "inicio": 453, "fim": 471, "nota": 8, "categoria": "acao" } ], "alertas": {{alerts}}, "sensivel": [], "revisao_humana": false }""");
            File.WriteAllText(Path.Combine(w, ProductionFolders.Report, TechnicalQaStep.ReportFile), $$"""
                { "arquivos": [ { "arquivo": "2 - horizontal\\GTA 6 TESTE - horizontal.mp4", "status": "APROVADO_TECNICO", "correcoes_de_audio": 1, "problemas": [], "avisos": [], "duracao_s": 401 },
                                { "arquivo": "3 - verticais\\01 - GTA 6 VOOU - vertical.mp4", "status": "APROVADO_TECNICO", "correcoes_de_audio": 0, "problemas": [], "avisos": [], "duracao_s": 18 } ] }
                """);
            File.WriteAllText(Path.Combine(w, ProductionFolders.Report, VisualQaStep.ReportFile), $$"""
                { "arquivos": [ { "arquivo": "{{Horizontal}}", "status": "APROVADO", "problemas": [] },
                                { "arquivo": "{{Vertical}}", "status": "{{verticalStatus}}", "problemas": [] } ], "refazer": [] }
                """);
            Directory.CreateDirectory(Path.Combine(w, "3 - verticais", "anterior", "20261126-021737"));
            await Runner.RunCycleAsync(default); // aprovacao
        }

        public ProductionJob Job => H.Job(Recording);

        public void Dispose() => H.Dispose();
    }

    [Fact]
    public async Task Report_lists_files_problems_and_waits_for_a_decision()
    {
        using var f = new Flow();
        await f.ReadyAsync(alerts: """["fala com palavrão aos 120 s"]""");

        var job = f.Job;
        Assert.Equal(ProductionStatus.WaitingApproval, job.Status);
        Assert.Contains("decisão", job.CurrentStep);
        var report = (await ApprovalStep.ReadReportAsync(f.Work, default))!;
        Assert.Equal(2, report["aprovados"]!.GetValue<int>());
        Assert.False(report["liberavel_automatico"]!.GetValue<bool>()); // há um alerta
        var vertical = report["arquivos"]!.AsArray().Single(a => a!["tipo"]!.ToString() == "vertical")!;
        Assert.Equal(8, vertical["nota"]!.GetValue<int>());
        Assert.Equal("GTA 6 – Voou", vertical["titulo"]!.ToString());
        Assert.Contains(report["problemas_corrigidos"]!.AsArray(), p => p!.ToString().Contains("refeita 1 vez"));
        Assert.Contains(report["problemas_corrigidos"]!.AsArray(), p => p!.ToString().Contains("loudness"));
        Assert.Contains(report["problemas_pendentes"]!.AsArray(), p => p!.ToString().Contains("palavrão"));
        Assert.True(File.Exists(Path.Combine(f.Work, ProductionFolders.Report, ApprovalStep.ReportText)));
    }

    [Fact]
    public async Task Approve_does_not_publish_and_release_copies_only_approved_files_to_the_inboxes()
    {
        using var f = new Flow();
        await f.ReadyAsync(verticalStatus: "REVISAO");
        var youtube = f.H.Env.Workspace.PathOf(WorkspaceFolder.YouTubeInbox);
        var vertical = f.H.Env.Workspace.PathOf(WorkspaceFolder.Inbox);

        Assert.Equal(CommandResult.NotAllowed, (await f.Decisions.ReleaseAsync(f.Id, null, default)).Result); // não aprovado
        Assert.Equal(CommandResult.Done, (await f.Decisions.ApproveAsync(f.Id, default)).Result);
        Assert.Equal(ProductionStatus.Approved, f.Job.Status);
        Assert.Empty(Directory.GetDirectories(youtube));
        Assert.Empty(Directory.GetDirectories(vertical));

        var (result, message) = await f.Decisions.ReleaseAsync(f.Id, null, default);
        Assert.Equal(CommandResult.Done, result);
        Assert.Contains("1 vídeo", message);
        var folder = Assert.Single(Directory.GetDirectories(youtube));
        Assert.Equal("GTA 6 TESTE", Path.GetFileName(folder));
        Assert.True(File.Exists(Path.Combine(folder, "legenda.txt")));
        Assert.True(File.Exists(Path.Combine(folder, "thumbnail.png")));
        Assert.True(File.Exists(Path.Combine(folder, "GTA 6 TESTE - horizontal.mp4")));
        Assert.Empty(Directory.GetDirectories(vertical)); // vertical em REVISAO não é liberado
        Assert.True(File.Exists(Path.Combine(f.Work, Horizontal))); // cópia: a pasta de trabalho fica como está

        var job = f.Job;
        Assert.Equal(ProductionStatus.ReadyToPublish, job.Status);
        Assert.Equal("GTA 6 TESTE", job.ReleasedFolders);
        Assert.Equal(CommandResult.NotAllowed, (await f.Decisions.ReleaseAsync(f.Id, null, default)).Result); // nunca duas vezes

        // A publicação é acompanhada pela fila.
        using (var db = f.H.Env.DbFactory.CreateDbContext())
        {
            db.Videos.Add(new Video { Id = Guid.NewGuid(), FolderName = "GTA 6 TESTE", State = VideoState.Published, RelativePath = "x", ContentHash = "h" });
            db.SaveChanges();
        }

        await f.Decisions.SyncPublishedAsync(default);
        Assert.Equal(ProductionStatus.Published, f.Job.Status);
    }

    [Fact]
    public async Task Release_moves_the_recording_and_the_work_folder_to_the_trash_and_purges_after_the_days()
    {
        using var f = new Flow();
        await f.ReadyAsync();
        var cleanup = new ProductionCleanup(f.H.Env.Workspace, f.H.Options, f.H.Env.Time);
        var decisions = new ProductionDecisions(f.H.Env.DbFactory, f.H.Env.Workspace, f.H.Env.Time, cleanup);
        var source = f.Job.SourcePath;
        var work = f.Work;
        Assert.True(File.Exists(source));

        // Aprovar sozinho não mexe em nada.
        Assert.Equal(CommandResult.Done, (await decisions.ApproveAsync(f.Id, default)).Result);
        Assert.True(File.Exists(source));
        Assert.True(Directory.Exists(work));

        var (result, message) = await decisions.ReleaseAsync(f.Id, null, default);
        Assert.Equal(CommandResult.Done, result);
        Assert.Contains("BAST LIXEIRA", message);

        // Os vídeos liberados ficam nas pastas de envio; gravação e edição saem do lugar, mas ainda existem na lixeira.
        Assert.True(File.Exists(Path.Combine(f.H.Env.Workspace.PathOf(WorkspaceFolder.YouTubeInbox), "GTA 6 TESTE", "GTA 6 TESTE - horizontal.mp4")));
        Assert.False(File.Exists(source));
        Assert.False(Directory.Exists(work));
        var trashes = cleanup.TrashFolders().ToList();
        Assert.Single(Directory.GetFiles(trashes[0]), p => p.EndsWith(Recording, StringComparison.Ordinal));
        Assert.Single(Directory.GetDirectories(trashes[1]));
        var job = f.Job;
        Assert.Equal(ProductionStatus.ReadyToPublish, job.Status);

        // Antes do prazo nada é apagado; depois dele, sai de vez.
        Assert.Equal(0, cleanup.Purge(force: true));
        f.H.Env.Time.Advance(TimeSpan.FromDays(f.H.Options.ProductionTrashDays) + TimeSpan.FromMinutes(1));
        Assert.Equal(2, cleanup.Purge(force: true));
        Assert.Empty(Directory.GetFileSystemEntries(trashes[0]));
        Assert.Empty(Directory.GetFileSystemEntries(trashes[1]));
    }

    [Fact]
    public async Task Cleanup_turned_off_keeps_everything_in_place()
    {
        using var f = new Flow();
        await f.ReadyAsync();
        f.H.Options.ProductionTrashDays = 0;
        var decisions = new ProductionDecisions(f.H.Env.DbFactory, f.H.Env.Workspace, f.H.Env.Time,
            new ProductionCleanup(f.H.Env.Workspace, f.H.Options, f.H.Env.Time));
        await decisions.ApproveAsync(f.Id, default);
        await decisions.ReleaseAsync(f.Id, null, default);

        Assert.True(File.Exists(f.Job.SourcePath));
        Assert.True(Directory.Exists(f.Work));
    }

    [Fact]
    public async Task Review_folder_links_approved_files_and_finish_releases_what_is_left()
    {
        using var f = new Flow();
        await f.ReadyAsync(verticalStatus: "REVISAO");
        var review = new ReviewFolder(f.H.Env.DbFactory, f.Decisions, f.H.Options);
        await review.SyncAsync(default);

        var root = review.Root!;
        var horizontal = Path.Combine(root, ReviewFolder.HorizontalFolder, "GTA 6 TESTE.mp4");
        Assert.Equal("mp4-h", File.ReadAllText(horizontal));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, ReviewFolder.VerticalFolder))); // REVISAO não entra
        Assert.True(File.Exists(Path.Combine(root, "LEIA-ME.txt")));
        await review.SyncAsync(default); // sem duplicar
        Assert.Single(Directory.GetFiles(Path.Combine(root, ReviewFolder.HorizontalFolder)));
        var status = await review.StatusAsync(false, default);
        Assert.Equal((1, 0, 0, 1), (status.Horizontals, status.Verticals, status.Removed, status.Jobs));

        var (result, message) = await review.FinishAsync(default);
        Assert.Equal(CommandResult.Done, result);
        Assert.Contains("1 vídeo", message);
        Assert.Equal(ProductionStatus.ReadyToPublish, f.Job.Status);
        Assert.Equal("GTA 6 TESTE", Path.GetFileName(Assert.Single(Directory.GetDirectories(f.H.Env.Workspace.PathOf(WorkspaceFolder.YouTubeInbox)))));
        Assert.False(File.Exists(horizontal)); // o link sai da pasta
        Assert.True(File.Exists(Path.Combine(f.Work, Horizontal))); // o original fica
        Assert.Equal(CommandResult.NotAllowed, (await review.FinishAsync(default)).Result); // pasta vazia
    }

    [Fact]
    public async Task Review_folder_leaves_out_deleted_files_and_rejects_a_job_with_everything_deleted()
    {
        using var f = new Flow();
        await f.ReadyAsync();
        var review = new ReviewFolder(f.H.Env.DbFactory, f.Decisions, f.H.Options);
        await review.SyncAsync(default);
        var root = review.Root!;
        File.Delete(Path.Combine(root, ReviewFolder.HorizontalFolder, "GTA 6 TESTE.mp4"));
        await review.SyncAsync(default); // apagado não volta
        Assert.Empty(Directory.GetFiles(Path.Combine(root, ReviewFolder.HorizontalFolder)));
        Assert.True(File.Exists(Path.Combine(f.Work, Horizontal)));

        await review.FinishAsync(default);
        Assert.Empty(Directory.GetDirectories(f.H.Env.Workspace.PathOf(WorkspaceFolder.YouTubeInbox)));
        Assert.Equal("01 - GTA 6 VOOU", Path.GetFileName(Assert.Single(Directory.GetDirectories(f.H.Env.Workspace.PathOf(WorkspaceFolder.Inbox)))));

        using var g = new Flow();
        await g.ReadyAsync();
        var other = new ReviewFolder(g.H.Env.DbFactory, g.Decisions, g.H.Options);
        await other.SyncAsync(default);
        foreach (var file in Directory.GetFiles(other.Root!, "*.mp4", SearchOption.AllDirectories)) File.Delete(file);
        await other.FinishAsync(default);
        Assert.Equal(ProductionStatus.Rejected, g.Job.Status);
        Assert.Empty(Directory.GetDirectories(g.H.Env.Workspace.PathOf(WorkspaceFolder.YouTubeInbox)));
    }

    [Fact]
    public async Task Review_folder_drops_links_of_jobs_decided_in_the_panel()
    {
        using var f = new Flow();
        await f.ReadyAsync();
        var review = new ReviewFolder(f.H.Env.DbFactory, f.Decisions, f.H.Options);
        await review.SyncAsync(default);
        Assert.Equal(2, Directory.GetFiles(review.Root!, "*.mp4", SearchOption.AllDirectories).Length);

        await f.Decisions.RejectAsync(f.Id, "não gostei", default);
        await review.SyncAsync(default);
        Assert.Empty(Directory.GetFiles(review.Root!, "*.mp4", SearchOption.AllDirectories));
        Assert.True(File.Exists(Path.Combine(f.Work, Horizontal)));
    }

    [Fact]
    public async Task Release_can_leave_files_out()
    {
        using var f = new Flow();
        await f.ReadyAsync();
        await f.Decisions.ApproveAsync(f.Id, default);
        await f.Decisions.ReleaseAsync(f.Id, [Horizontal], default);
        Assert.Empty(Directory.GetDirectories(f.H.Env.Workspace.PathOf(WorkspaceFolder.YouTubeInbox)));
        var folder = Assert.Single(Directory.GetDirectories(f.H.Env.Workspace.PathOf(WorkspaceFolder.Inbox)));
        Assert.Equal("01 - GTA 6 VOOU", Path.GetFileName(folder));
    }

    [Fact]
    public async Task Auto_release_only_with_the_switch_on_and_no_pending_items()
    {
        using var f = new Flow();
        await f.ReadyAsync();
        Assert.Equal(0, await f.Decisions.AutoReleaseAsync(default)); // interruptor desligado (padrão)
        Assert.Equal(ProductionStatus.WaitingApproval, f.Job.Status);

        using (var db = f.H.Env.DbFactory.CreateDbContext())
        {
            var settings = db.ScheduleSettings.FirstOrDefault() ?? db.ScheduleSettings.Add(new ScheduleSettings()).Entity;
            settings.AutoPublishApproved = true;
            db.SaveChanges();
        }

        Assert.Equal(1, await f.Decisions.AutoReleaseAsync(default));
        Assert.Equal(ProductionStatus.ReadyToPublish, f.Job.Status);
        Assert.NotNull(f.Job.ApprovedAtUtc);
        Assert.Single(Directory.GetDirectories(f.H.Env.Workspace.PathOf(WorkspaceFolder.YouTubeInbox)));
        Assert.Single(Directory.GetDirectories(f.H.Env.Workspace.PathOf(WorkspaceFolder.Inbox)));
    }

    [Fact]
    public async Task Auto_release_waits_when_there_is_any_alert()
    {
        using var f = new Flow();
        await f.ReadyAsync(alerts: """["dúvida"]""");
        using (var db = f.H.Env.DbFactory.CreateDbContext())
        {
            var settings = db.ScheduleSettings.FirstOrDefault() ?? db.ScheduleSettings.Add(new ScheduleSettings()).Entity;
            settings.AutoPublishApproved = true;
            db.SaveChanges();
        }

        Assert.Equal(0, await f.Decisions.AutoReleaseAsync(default));
        Assert.Equal(ProductionStatus.WaitingApproval, f.Job.Status);
    }

    [Fact]
    public async Task Reprocess_archives_the_outputs_and_resets_the_steps_reject_and_review_keep_files()
    {
        using var f = new Flow();
        await f.ReadyAsync();

        Assert.Equal(CommandResult.NotAllowed, (await f.Decisions.ReprocessAsync(f.Id, "integridade", null, default)).Result);
        var (result, _) = await f.Decisions.ReprocessAsync(f.Id, ThumbnailStep.StepName, "frase maior", default);
        Assert.Equal(CommandResult.Done, result);
        var job = f.Job;
        Assert.Equal(ProductionStatus.Queued, job.Status);
        string State(string name) => job.Steps.Single(s => s.Name == name).State.ToString();
        Assert.Equal("Pending", State(ThumbnailStep.StepName));
        Assert.Equal("Pending", State(TechnicalQaStep.StepName));
        Assert.Equal("Pending", State(VisualQaStep.StepName));
        Assert.Equal("Pending", State(ApprovalStep.StepName));
        Assert.Equal("Done", State(VerticalEditStep.StepName));
        Assert.Contains("frase maior", job.Steps.Single(s => s.Name == ThumbnailStep.StepName).Error); // chega ao Claude
        Assert.False(File.Exists(Path.Combine(f.Work, ProductionFolders.Thumbnails, "thumbnail.png")));
        Assert.Single(Directory.GetDirectories(Path.Combine(f.Work, ProductionFolders.Thumbnails, "anterior")));
        Assert.True(File.Exists(Path.Combine(f.Work, Vertical)));

        // Volta ao fim do pipeline e é reprovado: nada é apagado.
        using (var db = f.H.Env.DbFactory.CreateDbContext())
        {
            foreach (var s in db.ProductionSteps.Where(s => s.JobId == f.Id && s.Name != ApprovalStep.StepName)) s.State = ProductionStepState.Done;
            db.SaveChanges();
        }

        File.WriteAllText(Path.Combine(f.Work, ProductionFolders.Thumbnails, "thumbnail.png"), "png");
        await f.Runner.RunCycleAsync(default);
        Assert.Equal(ProductionStatus.WaitingApproval, f.Job.Status);
        Assert.Equal(CommandResult.Done, (await f.Decisions.ManualReviewAsync(f.Id, "conferir a legenda", default)).Result);
        Assert.Equal(ProductionStatus.NeedsHumanReview, f.Job.Status);
        var commands = new ProductionCommands(f.H.Env.DbFactory, f.Runner, new ProductionPipeline([]), f.H.Env.Time);
        Assert.Equal(CommandResult.Done, (await commands.ContinueAfterReviewAsync(f.Id, default)).Result);
        Assert.Equal(ProductionStatus.WaitingApproval, f.Job.Status); // tudo feito: volta para a aprovação
        Assert.Equal(CommandResult.Done, (await f.Decisions.RejectAsync(f.Id, "fraco", default)).Result);
        Assert.Equal(ProductionStatus.Rejected, f.Job.Status);
        Assert.True(File.Exists(Path.Combine(f.Work, Horizontal)));
        Assert.False(await f.Runner.RunCycleAsync(default));
    }
}
