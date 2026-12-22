using System.Text.Json.Nodes;
using Bast.Application.Production;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bast.Tests;

public class QaTests
{
    private static (StepContext Context, List<string> Logs, string Work) Context(TestEnvironment env)
    {
        var work = Path.Combine(env.Root, "trabalho", "job");
        foreach (var sub in ProductionFolders.All) Directory.CreateDirectory(Path.Combine(work, sub));
        File.WriteAllText(Path.Combine(work, ProductionFolders.Horizontal, "GTA 6 TESTE - horizontal.mp4"), "mp4");
        File.WriteAllText(Path.Combine(work, ProductionFolders.Vertical, "01 - GTA 6 VOOU - vertical.mp4"), "mp4");
        var logs = new List<string>();
        var job = new ProductionJob { Id = Guid.NewGuid(), SourceFileName = "x.mp4", SourcePath = "x.mp4", WorkFolder = work };
        return (new StepContext(job, work, (_, m, _, _) => logs.Add(m)), logs, work);
    }

    [Fact]
    public async Task Technical_qa_fixes_loudness_keeping_the_old_file_and_stops_for_review_when_rejected()
    {
        using var env = new TestEnvironment();
        var (context, logs, work) = Context(env);
        var tools = new FakeProductionTools();
        // Horizontal: alto demais, corrigido na 1ª tentativa. Vertical: tela preta, reprovado.
        tools.QaOutputs.Enqueue(FakeProductionTools.QaApproved.Replace("-14.2", "-9.5"));
        tools.QaOutputs.Enqueue(FakeProductionTools.QaApproved);
        tools.QaOutputs.Enqueue("""{"status":"REPROVADO","duration_s":30,"width":1080,"height":1920,"fps":60,"loudness_lufs":-14,"true_peak_dbtp":-2,"problems":["tela preta de 0 a 4 s"],"warnings":[]}""");

        var review = await Assert.ThrowsAsync<ProductionReviewException>(() => new TechnicalQaStep(tools).RunAsync(context, default));
        Assert.Contains("tela preta", review.Message);
        Assert.Contains("REPROVADO", review.Summary);
        Assert.Single(Directory.GetFiles(Path.Combine(work, ProductionFolders.Horizontal, "anterior"), "*antes da correção de áudio*"));
        Assert.Contains(logs, l => l.Contains("corrigindo só o áudio"));

        var report = JsonNode.Parse(File.ReadAllText(Path.Combine(work, ProductionFolders.Report, TechnicalQaStep.ReportFile)))!;
        Assert.Equal(1, report["arquivos"]![0]!["correcoes_de_audio"]!.GetValue<int>());
        Assert.Equal("REPROVADO", report["arquivos"]![1]!["status"]!.ToString());
    }

    [Fact]
    public void Audio_fix_only_outside_the_target()
    {
        Assert.False(TechnicalQaStep.NeedsAudioFix(JsonNode.Parse(FakeProductionTools.QaApproved)!.AsObject()));
        Assert.True(TechnicalQaStep.NeedsAudioFix(JsonNode.Parse("""{"loudness_lufs":-16.5,"true_peak_dbtp":-3}""")!.AsObject()));
        Assert.True(TechnicalQaStep.NeedsAudioFix(JsonNode.Parse("""{"loudness_lufs":-14,"true_peak_dbtp":-0.2}""")!.AsObject()));
    }

    private static void WriteVisual(string work, string json) =>
        File.WriteAllText(Path.Combine(work, ProductionFolders.Report, VisualQaStep.ReportFile), json);

    private const string Horizontal = "2 - horizontal/GTA 6 TESTE - horizontal.mp4";
    private const string Vertical = "3 - verticais/01 - GTA 6 VOOU - vertical.mp4";

    [Fact]
    public async Task Visual_qa_requires_a_verdict_for_every_final_file()
    {
        using var env = new TestEnvironment();
        var (context, _, work) = Context(env);
        var step = new VisualQaStep();

        Assert.Contains("não encontrado", (await step.CheckAsync(context, default)).Problems.Single());

        WriteVisual(work, $$"""{ "arquivos": [ { "arquivo": "{{Horizontal}}", "status": "OK" } ] }""");
        var check = await step.CheckAsync(context, default);
        Assert.Contains(check.Problems, p => p.Contains("status deve ser"));
        Assert.Contains(check.Problems, p => p.Contains("Falta o veredito") && p.Contains("vertical"));

        WriteVisual(work, $$"""{ "arquivos": [ { "arquivo": "{{Horizontal}}", "status": "APROVADO" }, { "arquivo": "{{Vertical}}", "status": "REVISAO", "problemas": [ { "t": 8.5, "descricao": "pessoa ao fundo na webcam" } ] } ] }""");
        check = await step.CheckAsync(context, default);
        Assert.Empty(check.Problems);
        Assert.Contains("pessoa ao fundo", check.Review);

        WriteVisual(work, $$"""{ "arquivos": [ { "arquivo": "{{Horizontal}}", "status": "APROVADO" }, { "arquivo": "{{Vertical}}", "status": "APROVADO" } ], "refazer": [ { "etapa": "thumbnails", "ajuste": "x" } ] }""");
        Assert.Contains((await step.CheckAsync(context, default)).Problems, p => p.Contains("não pode ser refeita"));
    }

    [Fact]
    public async Task Visual_qa_redo_archives_the_outputs_resets_the_steps_and_stops_after_two_rounds()
    {
        using var h = new ProductionHarness(new BlockingStep("analise-midia"));
        var pipeline = new ProductionPipeline([new IntegrityStep(h.Env.Analyzer), new VisualQaStep()]);
        var runner = new ProductionRunner(h.Env.DbFactory, pipeline, h.Options, h.Disk, h.Env.Time, NullLogger<ProductionRunner>.Instance);
        var commands = new ProductionCommands(h.Env.DbFactory, runner, pipeline, h.Env.Time);
        h.Env.Analyzer.Handler = _ => Bast.Application.Import.VideoAnalysisResult.Ok(new Bast.Application.Import.VideoAnalysis(698, 1920, 1080, "hevc", "aac", 60, null, "mp4", 4));
        h.Record("2026-11-26 21-00-00.mp4");
        await h.ScanUntilStableAsync();
        var id = h.Job("2026-11-26 21-00-00.mp4").Id;
        await commands.AuthorizeAsync(id, default);
        await runner.RunCycleAsync(default); // integridade

        void AllDoneUntilVisual()
        {
            using var db = h.Env.DbFactory.CreateDbContext();
            foreach (var s in db.ProductionSteps.Where(s => s.JobId == id && s.Name != VisualQaStep.StepName && s.Name != "aprovacao"))
            {
                s.State = ProductionStepState.Done;
            }

            db.SaveChanges();
        }

        var work = h.Job("2026-11-26 21-00-00.mp4").WorkFolder!;
        void Render()
        {
            File.WriteAllText(Path.Combine(work, ProductionFolders.Horizontal, "GTA 6 TESTE - horizontal.mp4"), "mp4");
            File.WriteAllText(Path.Combine(work, ProductionFolders.Vertical, "01 - GTA 6 VOOU - vertical.mp4"), "mp4");
        }

        var redo = $$"""{ "arquivos": [ { "arquivo": "{{Horizontal}}", "status": "APROVADO" }, { "arquivo": "{{Vertical}}", "status": "REPROVADO", "problemas": [ { "t": 8.5, "descricao": "HUD cortado na borda", "acao": "refazer" } ] } ], "refazer": [ { "etapa": "edicao-vertical", "ajuste": "foco 0.55 de 450 a 460" } ] }""";
        for (var round = 1; round <= 2; round++)
        {
            Render();
            AllDoneUntilVisual();
            WriteVisual(work, redo);
            var (result, message, _) = await commands.CompleteExternalAsync(id, VisualQaStep.StepName, default);
            Assert.Equal(CommandResult.Done, result);
            Assert.Contains($"rodada {round}", message);
            var job = h.Job("2026-11-26 21-00-00.mp4");
            Assert.Equal(ProductionStepState.Pending, job.Steps.Single(s => s.Name == VerticalEditStep.StepName).State);
            Assert.Equal(ProductionStepState.Pending, job.Steps.Single(s => s.Name == TechnicalQaStep.StepName).State);
            Assert.Equal(ProductionStepState.Pending, job.Steps.Single(s => s.Name == VisualQaStep.StepName).State);
            Assert.Equal(ProductionStepState.Done, job.Steps.Single(s => s.Name == HorizontalEditStep.StepName).State);
            Assert.False(File.Exists(Path.Combine(work, Vertical)));
            Assert.True(File.Exists(Path.Combine(work, Horizontal)));
        }

        Assert.Equal(2, Directory.GetDirectories(Path.Combine(work, ProductionFolders.Vertical, "anterior")).Length);

        // Terceira vez pedindo para refazer: revisão humana.
        Render();
        AllDoneUntilVisual();
        WriteVisual(work, redo);
        var (last, lastMessage, _) = await commands.CompleteExternalAsync(id, VisualQaStep.StepName, default);
        Assert.Equal(CommandResult.Done, last);
        Assert.Contains("revisão humana", lastMessage);
        Assert.Equal(ProductionStatus.NeedsHumanReview, h.Job("2026-11-26 21-00-00.mp4").Status);
        Assert.True(File.Exists(Path.Combine(work, Vertical))); // nada foi movido nesta vez
    }
}
