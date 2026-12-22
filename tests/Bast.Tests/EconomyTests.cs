using System.Text.Json.Nodes;
using Bast.Application;
using Bast.Application.Production;
using Bast.Domain;

namespace Bast.Tests;

/// <summary>Fluxo econômico: plano completado localmente, deduplicação das chamadas e reaproveitamento do parecer visual.</summary>
public class EconomyTests
{
    /// <summary>Ferramentas com respostas programadas para pacote_edicao.py (o script real é testado em Python).</summary>
    private sealed class ScriptedTools(Func<IReadOnlyList<string>, ToolResult> completar) : IProductionTools
    {
        public string? Ffmpeg => "ffmpeg.exe";
        public string? Ffprobe => "ffprobe.exe";
        public string? Python { get; init; } = "python.exe";
        public string ScriptsFolder => "scripts";
        public int Calls { get; private set; }
        public Task<ToolResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken ct) => throw new NotSupportedException();

        public Task<ToolResult> RunScriptAsync(string script, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            Assert.Equal("pacote_edicao.py", script);
            Assert.Equal("completar", arguments[0]);
            Calls++;
            return Task.FromResult(completar(arguments));
        }
    }

    private const string ValidPlan = """
        { "versao": 1, "titulo": "GTA 6 – Teste", "horizontal": { "teaser": null, "trechos": [[10, 100]] },
          "webcam_oculta": [], "voz_abaixar": [], "sensivel": [], "verticais": [], "thumbnail": { "segundo": 50 }, "alertas": [], "revisao_humana": false }
        """;

    private static (StepContext Context, string Analysis) Context(TestEnvironment env)
    {
        var work = Path.Combine(env.Root, "trabalho", "job");
        foreach (var sub in ProductionFolders.All) Directory.CreateDirectory(Path.Combine(work, sub));
        var job = new ProductionJob { Id = Guid.NewGuid(), SourceFileName = "x.mp4", SourcePath = "x.mp4", WorkFolder = work, DurationSeconds = 600 };
        return (new StepContext(job, work, (_, _, _, _) => { }), Path.Combine(work, ProductionFolders.Analysis));
    }

    [Fact]
    public async Task Old_plan_without_decisions_is_checked_as_before_and_never_calls_the_completer()
    {
        using var env = new TestEnvironment();
        var (context, analysis) = Context(env);
        File.WriteAllText(Path.Combine(analysis, SelectionStep.PlanFile), ValidPlan);
        var tools = new ScriptedTools(_ => throw new InvalidOperationException("não devia completar"));

        var check = await new SelectionStep(tools).CheckAsync(context, default);

        Assert.Empty(check.Problems);
        Assert.Equal(0, tools.Calls);
        Assert.Empty((await new SelectionStep().CheckAsync(context, default)).Problems); // sem ferramentas (testes antigos)
    }

    [Fact]
    public async Task Decisions_are_completed_locally_and_field_errors_come_back_short()
    {
        using var env = new TestEnvironment();
        var (context, analysis) = Context(env);
        File.WriteAllText(Path.Combine(analysis, EditPackage.DecisionsFile), """{ "horizontal": { "trechos": ["S9999"] } }""");
        var fail = new ScriptedTools(_ => new ToolResult(2, """{"erros": [{"campo": "horizontal.trechos[0]", "motivo": "ID desconhecido: S9999"}]}""", ""));

        var check = await new SelectionStep(fail).CheckAsync(context, default);
        Assert.Equal("decisoes_edicao.json → horizontal.trechos[0]: ID desconhecido: S9999", Assert.Single(check.Problems));
        Assert.False(File.Exists(Path.Combine(analysis, SelectionStep.PlanFile)));

        // Correção: o completador grava o plano e a conferência de sempre roda sobre ele.
        var ok = new ScriptedTools(args =>
        {
            File.WriteAllText(Path.Combine(args[1], SelectionStep.PlanFile), ValidPlan);
            return new ToolResult(0, """{"ok": true}""", "");
        });
        check = await new SelectionStep(ok).CheckAsync(context, default);
        Assert.Empty(check.Problems);
        Assert.Equal(1, ok.Calls);

        // Repetir a mesma entrega: o plano já é mais novo que as decisões, nada é completado de novo.
        check = await new SelectionStep(ok).CheckAsync(context, default);
        Assert.Empty(check.Problems);
        Assert.Equal(1, ok.Calls);

        // Decisões novas (cache invalidado pela data): completa outra vez.
        File.SetLastWriteTimeUtc(Path.Combine(analysis, EditPackage.DecisionsFile), DateTime.UtcNow.AddMinutes(5));
        await new SelectionStep(ok).CheckAsync(context, default);
        Assert.Equal(2, ok.Calls);
    }

    [Fact]
    public async Task Completer_crash_or_missing_python_is_a_clear_problem()
    {
        using var env = new TestEnvironment();
        var (context, analysis) = Context(env);
        File.WriteAllText(Path.Combine(analysis, EditPackage.DecisionsFile), "{}");

        var crash = new ScriptedTools(_ => new ToolResult(1, "", "Traceback\nValueError: quebrou"));
        Assert.Contains("ValueError: quebrou", Assert.Single((await new SelectionStep(crash).CheckAsync(context, default)).Problems));

        var noPython = new ScriptedTools(_ => throw new InvalidOperationException()) { Python = null };
        Assert.Contains("Python", Assert.Single((await new SelectionStep(noPython).CheckAsync(context, default)).Problems));
    }

    [Fact]
    public async Task Only_one_of_simultaneous_claims_wins_and_a_new_version_or_expiry_frees_the_work()
    {
        using var env = new TestEnvironment();
        var work = Path.Combine(env.Root, "job");
        var now = new DateTime(2026, 12, 8, 18, 0, 0, DateTimeKind.Utc);
        var v1 = ProductionClaims.Version("selecao", 0, null);

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => ProductionClaims.TryClaim(work, "selecao", v1, $"s{i}", now, out _))));
        Assert.Equal(1, results.Count(r => r));

        Assert.False(ProductionClaims.TryClaim(work, "selecao", v1, "outra", now.AddMinutes(30), out var holder));
        Assert.Contains("owner", holder);

        // Entrega recusada (tentativas + erro mudam a versão): a correção pode ser reservada.
        var v2 = ProductionClaims.Version("selecao", 1, "horizontal.trechos vazio");
        Assert.NotEqual(v1, v2);
        Assert.True(ProductionClaims.TryClaim(work, "selecao", v2, "correcao", now, out _));

        // Sessão que caiu: a reserva vence e o trabalho volta a ficar disponível.
        File.SetLastWriteTimeUtc(ProductionClaims.PathOf(work, "selecao", v1), now.AddHours(-3));
        Assert.True(ProductionClaims.TryClaim(work, "selecao", v1, "retomada", now, out _));
    }

    private const string Horizontal = "2 - horizontal/GTA 6 TESTE - horizontal.mp4";
    private const string Vertical = "3 - verticais/01 - GTA 6 VOOU - vertical.mp4";

    [Fact]
    public async Task Visual_verdict_is_reused_only_for_identical_files_with_the_same_criteria_and_plan()
    {
        using var env = new TestEnvironment();
        var (context, analysis) = Context(env);
        var work = context.WorkFolder;
        File.WriteAllText(Path.Combine(work, Horizontal), "horizontal v1");
        File.WriteAllText(Path.Combine(work, Vertical), "vertical v1");
        File.WriteAllText(Path.Combine(analysis, SelectionStep.PlanFile), ValidPlan);
        var report = Path.Combine(work, ProductionFolders.Report, VisualQaStep.ReportFile);
        var on = new VisualQaStep(new BastOptions { ProductionEconomyQaReuse = true });

        // 1ª entrega: revisão completa dos dois arquivos; o vertical pede refazer.
        File.WriteAllText(report, $$"""{ "arquivos": [ { "arquivo": "{{Horizontal}}", "status": "APROVADO" }, { "arquivo": "{{Vertical}}", "status": "REPROVADO" } ], "refazer": [ { "etapa": "edicao-vertical", "ajuste": "foco" } ] }""");
        var first = await on.CheckAsync(context, default);
        Assert.Empty(first.Problems);
        Assert.Equal(["edicao-vertical"], first.Redo);

        // Correção: horizontal idêntico pode reaproveitar; vertical mudou e foi revisto.
        File.WriteAllText(Path.Combine(work, Vertical), "vertical v2");
        var reuse = $$"""{ "arquivos": [ { "arquivo": "{{Horizontal}}", "status": "APROVADO", "reaproveitado": true }, { "arquivo": "{{Vertical}}", "status": "APROVADO" } ] }""";
        File.WriteAllText(report, reuse);
        var second = await on.CheckAsync(context, default);
        Assert.Empty(second.Problems);
        Assert.Null(second.Review);

        // Arquivo alterado não reaproveita.
        File.WriteAllText(Path.Combine(work, Horizontal), "horizontal v2");
        File.WriteAllText(report, reuse);
        Assert.Contains("o arquivo mudou", Assert.Single((await on.CheckAsync(context, default)).Problems));

        // Mudança global no plano (voz abaixada) obriga a rever tudo, mesmo com o arquivo idêntico ao último parecer.
        File.WriteAllText(Path.Combine(work, Horizontal), "horizontal v1");
        File.WriteAllText(report, $$"""{ "arquivos": [ { "arquivo": "{{Horizontal}}", "status": "APROVADO" }, { "arquivo": "{{Vertical}}", "status": "APROVADO" } ] }""");
        Assert.Empty((await on.CheckAsync(context, default)).Problems);
        File.WriteAllText(Path.Combine(analysis, SelectionStep.PlanFile), ValidPlan.Replace("\"voz_abaixar\": []", "\"voz_abaixar\": [[20, 21]]"));
        File.WriteAllText(report, reuse);
        Assert.Contains("voz abaixada", Assert.Single((await on.CheckAsync(context, default)).Problems));

        // Chave desligada (fluxo anterior): nenhum reaproveitamento é aceito.
        Assert.Contains("desligado", Assert.Single((await new VisualQaStep().CheckAsync(context, default)).Problems));
    }

    [Fact]
    public void Criteria_change_invalidates_the_previous_verdict()
    {
        var previous = JsonNode.Parse($$"""{ "criterios": "qa-visual-v0", "dependencias": "", "arquivos": { "a.mp4": { "sha256": "x", "status": "APROVADO" } } }""")!.AsObject();
        Assert.Contains("critérios", QaReuse.WhyNot(previous, Path.GetTempPath(), "a.mp4", "x"));
    }
}
