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
