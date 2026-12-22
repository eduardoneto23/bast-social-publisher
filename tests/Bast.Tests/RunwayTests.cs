using System.Net;
using System.Text;
using System.Text.Json;
using Bast.Application;
using Bast.Application.Import;
using Bast.Application.Runway;
using Bast.Connectors.Runway;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Bast.Tests;

/// <summary>Runway simulado: nenhum teste fala com a API real nem gasta créditos.</summary>
public sealed class FakeRunway : HttpMessageHandler, IHttpClientFactory
{
    public List<(HttpMethod Method, string Url, string? Body, string? Auth, string? Version)> Calls { get; } = [];
    public List<string> TaskBodies { get; } = [];
    public Queue<string> TaskStates { get; } = new();
    public string? FailureCode { get; set; }
    public int CreatedTasks { get; private set; }
    public bool DropCreate { get; set; }
    public int RateLimitCreates { get; set; }
    public int EstimatedCredits { get; set; } = 15;
    public bool RejectKey { get; set; }

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Calls.Add((request.Method, url, body, request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("X-Runway-Version", out var v) ? v.First() : null));

        if (url.StartsWith("https://api.dev.runwayml.com/", StringComparison.Ordinal) && RejectKey)
        {
            return Json(HttpStatusCode.Unauthorized, """{"error":"Invalid API key"}""");
        }

        var path = request.RequestUri.AbsolutePath;
        if (url == "https://upload.test/bucket") return new HttpResponseMessage(HttpStatusCode.NoContent);
        if (url == "https://out.test/result.mp4") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("clip")) };
        if (path == "/v1/organization") return Json(HttpStatusCode.OK, """{"creditBalance":1000}""");
        if (path == "/v1/uploads")
        {
            return Json(HttpStatusCode.OK, """{"uploadUrl":"https://upload.test/bucket","fields":{"key":"k1","policy":"p1"},"runwayUri":"runway://upload/1"}""");
        }

        if (request.Method == HttpMethod.Post && path is "/v1/image_to_video" or "/v1/text_to_video" or "/v1/video_to_video")
        {
            if (DropCreate) throw new HttpRequestException("conexão caiu");
            if (RateLimitCreates > 0)
            {
                RateLimitCreates--;
                return Json(HttpStatusCode.TooManyRequests, """{"error":"Too many requests"}""");
            }

            CreatedTasks++;
            TaskBodies.Add(path + " " + body);
            return Json(HttpStatusCode.OK, $$$"""{"id":"task-1","estimatedCost":{"credits":{{{EstimatedCredits}}}}}""");
        }

        if (path == "/v1/tasks/task-1")
        {
            var status = TaskStates.Count > 1 ? TaskStates.Dequeue() : TaskStates.Count == 1 ? TaskStates.Peek() : "PENDING";
            var output = status == "SUCCEEDED" ? """["https://out.test/result.mp4"]""" : "[]";
            var failure = status == "FAILED" ? $$""","failure":"recusado","failureCode":"{{FailureCode}}" """ : "";
            return Json(HttpStatusCode.OK, $$$"""{"id":"task-1","status":"{{{status}}}","progress":0.5,"output":{{{output}}},"cost":{"credits":{{{EstimatedCredits}}}}{{{failure}}}}""");
        }

        return Json(HttpStatusCode.NotFound, """{"error":"not found"}""");
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public sealed class FakeRunwayMedia : IRunwayMedia
{
    public List<string> Calls { get; } = [];
    public string? PrependError { get; set; }

    public Task<string?> ExtractFrameAsync(string video, double seconds, string output, CancellationToken ct) => Write(output, FormattableString.Invariant($"frame {seconds}"));

    public Task<string?> PrepareClipAsync(string video, double? start, double? end, string output, CancellationToken ct) =>
        Write(output, FormattableString.Invariant($"prepare {start}-{end}"));

    public Task<string?> PrependAsync(string clip, string video, string output, CancellationToken ct) =>
        PrependError is { } e ? Task.FromResult<string?>(e) : Write(output, "prepend");

    public Task<string?> SpliceAsync(string video, string edited, double start, double end, string output, CancellationToken ct) =>
        Write(output, FormattableString.Invariant($"splice {start}-{end}"));

    private Task<string?> Write(string output, string call)
    {
        Calls.Add(call);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output, call);
        return Task.FromResult<string?>(null);
    }
}

public sealed class RunwayHarness : IDisposable
{
    public TestEnvironment Env { get; } = new();
    public FakeRunway Http { get; } = new();
    public FakeRunwayMedia Media { get; } = new();
    public MemorySecrets Secrets { get; } = new();
    public RunwayOptions Options { get; } = new();
    public RunwayAuth Auth { get; }
    public RunwayStudio Studio { get; private set; }

    public RunwayHarness(bool connected = true)
    {
        if (connected) Secrets.Set(RunwayAuth.KeySecret, "test-key");
        var client = new RunwayClient(Http, Microsoft.Extensions.Options.Options.Create(Options));
        Auth = new RunwayAuth(Secrets, client);
        Studio = NewStudio();
    }

    /// <summary>Simula o serviço reiniciado: mesma pasta e mesmo estado em disco, objeto novo.</summary>
    public RunwayStudio NewStudio()
    {
        var client = new RunwayClient(Http, Microsoft.Extensions.Options.Options.Create(Options));
        Studio = new RunwayStudio(Env.Workspace, Auth, client, Media, Env.Analyzer, Env.DbFactory, new BastOptions(),
            Microsoft.Extensions.Options.Options.Create(Options), Env.Time, NullLogger<RunwayStudio>.Instance);
        return Studio;
    }

    public string Request(string name, string order, bool video = true, bool image = false)
    {
        var folder = Path.Combine(Env.Workspace.Root, RunwayStudio.FolderName, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, RunwayOrder.FileName), order);
        if (video) File.WriteAllText(Path.Combine(folder, "corte.mp4"), "video");
        if (image) File.WriteAllText(Path.Combine(folder, "foto.jpg"), "image");
        Settle(folder);
        return folder;
    }

    /// <summary>Arquivos "parados" há um minuto no relógio do teste.</summary>
    public void Settle(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            File.SetLastWriteTimeUtc(file, Env.Time.GetUtcNow().UtcDateTime.AddMinutes(-1));
        }
    }

    public async Task CycleAsync(TimeSpan? advance = null)
    {
        await Studio.RunCycleAsync(CancellationToken.None);
        Env.Time.Advance(advance ?? TimeSpan.FromSeconds(15));
    }

    public static JsonElement State(string folder) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, RunwayStudio.StateFile))).RootElement;

    public List<Notification> Notifications()
    {
        using var db = Env.DbFactory.CreateDbContext();
        return db.Notifications.AsNoTracking().Where(n => n.Kind == NotificationKind.RunwayAlert).ToList();
    }

    public void Dispose() => Env.Dispose();
}

public sealed class RunwayTests
{
    [Fact]
    public async Task Hook_is_generated_from_a_frame_of_the_cut_and_joined_before_it()
    {
        using var h = new RunwayHarness();
        h.Http.TaskStates.Enqueue("RUNNING");
        h.Http.TaskStates.Enqueue("SUCCEEDED");
        var folder = h.Request("gancho", "modo: gancho\nprompt: explosão em câmera lenta\nquadro: 4.5");

        await h.CycleAsync();
        Assert.Equal("processando", RunwayHarness.State(folder).GetProperty("Estado").GetString());
        Assert.Contains("frame 4.5", h.Media.Calls);
        var body = Assert.Single(h.Http.TaskBodies);
        Assert.StartsWith("/v1/image_to_video ", body);
        Assert.Contains("\"model\":\"gen4_turbo\"", body);
        Assert.Contains("\"promptImage\":\"runway://upload/1\"", body);
        Assert.Contains("\"ratio\":\"720:1280\"", body);
        Assert.Contains("\"duration\":3", body);
        var create = h.Http.Calls.Single(c => c.Url.EndsWith("/v1/image_to_video"));
        Assert.Equal("Bearer test-key", create.Auth);
        Assert.Equal("2024-11-06", create.Version);
        // O envio do arquivo vai ao endereço assinado, nunca com a chave.
        Assert.All(h.Http.Calls.Where(c => c.Url.StartsWith("https://upload.test", StringComparison.Ordinal)), c => Assert.Null(c.Auth));

        await h.CycleAsync();
        Assert.Equal("processando", RunwayHarness.State(folder).GetProperty("Estado").GetString());
        await h.CycleAsync();

        var state = RunwayHarness.State(folder);
        Assert.Equal("pronto", state.GetProperty("Estado").GetString());
        Assert.True(File.Exists(Path.Combine(folder, "resultado", "corte - runway gancho.mp4")));
        Assert.True(File.Exists(Path.Combine(folder, "resultado", "corte - com gancho.mp4")));
        Assert.True(File.Exists(Path.Combine(folder, RunwayStudio.OkFile)));
        Assert.Contains("pronto", Assert.Single(h.Notifications()).Text);
        Assert.Equal(15, h.Studio.GetOverview().SpentToday);

        // Pronto não é refeito.
        await h.CycleAsync();
        await h.CycleAsync();
        Assert.Equal(1, h.Http.CreatedTasks);
    }

    [Fact]
    public async Task Request_above_the_per_request_cap_is_refused_without_calling_runway_and_retried_after_the_fix()
    {
        using var h = new RunwayHarness();
        h.Options.MaxCreditsPerRequest = 20;
        var folder = h.Request("caro", "modo: gancho\nprompt: algo\nduracao: 10");

        await h.CycleAsync();
        Assert.Equal("pedido-invalido", RunwayHarness.State(folder).GetProperty("Estado").GetString());
        Assert.Contains("50 créditos", File.ReadAllText(Path.Combine(folder, RunwayStudio.ErrorFile)));
        Assert.DoesNotContain(h.Http.Calls, c => c.Url.Contains("/v1/", StringComparison.Ordinal));

        // Sem mudança, continua parado.
        await h.CycleAsync();
        Assert.Equal(0, h.Http.CreatedTasks);

        File.WriteAllText(Path.Combine(folder, RunwayOrder.FileName), "modo: gancho\nprompt: algo\nduracao: 4");
        File.SetLastWriteTimeUtc(Path.Combine(folder, RunwayOrder.FileName), h.Env.Time.GetUtcNow().UtcDateTime);
        await h.CycleAsync(TimeSpan.FromSeconds(30));
        await h.CycleAsync();
        Assert.Equal(1, h.Http.CreatedTasks);
        Assert.False(File.Exists(Path.Combine(folder, RunwayStudio.ErrorFile)));
    }

    [Fact]
    public async Task Daily_cap_holds_the_request_for_the_next_day()
    {
        using var h = new RunwayHarness();
        h.Options.DailyCredits = 10;
        var folder = h.Request("dia", "modo: gancho\nprompt: algo");

        await h.CycleAsync();
        var state = RunwayHarness.State(folder);
        Assert.Equal("aguardando", state.GetProperty("Estado").GetString());
        Assert.Contains("amanhã", state.GetProperty("Mensagem").GetString());
        Assert.Equal(0, h.Http.CreatedTasks);
    }

    [Fact]
    public async Task Create_without_response_is_uncertain_and_never_repeated()
    {
        using var h = new RunwayHarness();
        h.Http.DropCreate = true;
        var folder = h.Request("incerto", "modo: gancho\nprompt: algo");

        await h.CycleAsync();
        await h.CycleAsync(TimeSpan.FromHours(1));
        await h.CycleAsync();

        Assert.Equal("erro", RunwayHarness.State(folder).GetProperty("Estado").GetString());
        Assert.Single(h.Http.Calls, c => c.Url.EndsWith("/v1/image_to_video", StringComparison.Ordinal));
        Assert.Contains("incerto", Assert.Single(h.Notifications()).Text);
        Assert.Equal(15, h.Studio.GetOverview().SpentToday);
    }

    [Fact]
    public async Task Service_stopped_while_sending_turns_into_an_error_without_resending()
    {
        using var h = new RunwayHarness();
        var folder = h.Request("parou", "modo: gancho\nprompt: algo");
        File.WriteAllText(Path.Combine(folder, RunwayStudio.StateFile), """{"Estado":"enviando","CriadoEmUtc":"2026-11-14T11:59:00Z"}""");

        await h.NewStudio().RunCycleAsync(CancellationToken.None);

        Assert.Equal("erro", RunwayHarness.State(folder).GetProperty("Estado").GetString());
        Assert.Equal(0, h.Http.CreatedTasks);
        Assert.DoesNotContain(h.Http.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Rate_limited_create_waits_and_tries_again()
    {
        using var h = new RunwayHarness();
        h.Http.RateLimitCreates = 1;
        var folder = h.Request("limite", "modo: gancho\nprompt: algo");

        await h.CycleAsync();
        Assert.Equal("aguardando", RunwayHarness.State(folder).GetProperty("Estado").GetString());
        await h.CycleAsync();
        Assert.Equal(0, h.Http.CreatedTasks);

        h.Env.Time.Advance(TimeSpan.FromMinutes(5));
        await h.CycleAsync();
        Assert.Equal(1, h.Http.CreatedTasks);
        Assert.Equal("processando", RunwayHarness.State(folder).GetProperty("Estado").GetString());
    }

    [Fact]
    public async Task Edit_sends_the_range_to_aleph_and_puts_it_back_into_the_whole_video()
    {
        using var h = new RunwayHarness();
        h.Options.MaxCreditsPerRequest = 600;
        h.Http.TaskStates.Enqueue("SUCCEEDED");
        var folder = h.Request("editar", "modo: editar\nprompt: troque o céu por um pôr do sol\ntrecho: 12-30");

        await h.CycleAsync();
        Assert.Contains("prepare 12-30", h.Media.Calls);
        var body = Assert.Single(h.Http.TaskBodies);
        Assert.StartsWith("/v1/video_to_video ", body);
        Assert.Contains("\"model\":\"aleph2\"", body);
        Assert.Contains("\"videoUri\":\"runway://upload/1\"", body);

        await h.CycleAsync();
        Assert.Equal("pronto", RunwayHarness.State(folder).GetProperty("Estado").GetString());
        Assert.Contains("splice 12-30", h.Media.Calls);
        Assert.True(File.Exists(Path.Combine(folder, "resultado", "corte - editado.mp4")));
    }

    [Fact]
    public async Task Edit_of_a_video_longer_than_30_seconds_without_range_is_refused()
    {
        using var h = new RunwayHarness();
        h.Env.Analyzer.Handler = _ => VideoAnalysisResult.Ok(new VideoAnalysis(58, 1080, 1920, "h264", "aac", 30, 5_000_000, "mov,mp4"));
        var folder = h.Request("longo", "modo: editar\nprompt: algo");

        await h.CycleAsync();
        Assert.Equal("pedido-invalido", RunwayHarness.State(folder).GetProperty("Estado").GetString());
        Assert.Contains("trecho", File.ReadAllText(Path.Combine(folder, RunwayStudio.ErrorFile)));
        Assert.Equal(0, h.Http.CreatedTasks);
    }

    [Fact]
    public async Task Broll_with_only_text_uses_text_to_video_without_upload()
    {
        using var h = new RunwayHarness();
        h.Options.MaxCreditsPerRequest = 100;
        var folder = h.Request("broll", "modo: broll\nprompt: cidade neon à noite\nformato: horizontal", video: false);

        await h.CycleAsync();
        var body = Assert.Single(h.Http.TaskBodies);
        Assert.StartsWith("/v1/text_to_video ", body);
        Assert.Contains("\"model\":\"gen4.5\"", body);
        Assert.Contains("\"ratio\":\"1280:720\"", body);
        Assert.DoesNotContain(h.Http.Calls, c => c.Url.EndsWith("/v1/uploads", StringComparison.Ordinal));
        Assert.Equal("processando", RunwayHarness.State(folder).GetProperty("Estado").GetString());
    }

    [Fact]
    public async Task Broll_with_an_image_starts_from_the_image()
    {
        using var h = new RunwayHarness();
        var folder = h.Request("foto", "modo: broll\nprompt: a câmera gira\nqualidade: alta\nduracao: 2", video: false, image: true);

        await h.CycleAsync();
        var body = Assert.Single(h.Http.TaskBodies);
        Assert.StartsWith("/v1/image_to_video ", body);
        Assert.Contains("\"model\":\"gen4.5\"", body);
        Assert.Contains("\"ratio\":\"720:1280\"", body);
        Assert.Equal("processando", RunwayHarness.State(folder).GetProperty("Estado").GetString());
    }

    [Fact]
    public async Task Moderation_failure_is_an_error_with_a_clear_reason()
    {
        using var h = new RunwayHarness();
        h.Http.TaskStates.Enqueue("FAILED");
        h.Http.FailureCode = "SAFETY.INPUT.TEXT";
        var folder = h.Request("moderado", "modo: gancho\nprompt: algo");

        await h.CycleAsync();
        await h.CycleAsync();

        Assert.Equal("erro", RunwayHarness.State(folder).GetProperty("Estado").GetString());
        Assert.Contains("moderação", File.ReadAllText(Path.Combine(folder, RunwayStudio.ErrorFile)));
        Assert.Contains("falhou", Assert.Single(h.Notifications()).Text);
    }

    [Fact]
    public async Task Failed_join_keeps_the_runway_clip_and_says_so()
    {
        using var h = new RunwayHarness();
        h.Http.TaskStates.Enqueue("SUCCEEDED");
        h.Media.PrependError = "o ffmpeg falhou.";
        var folder = h.Request("juntar", "modo: gancho\nprompt: algo");

        await h.CycleAsync();
        await h.CycleAsync();

        var state = RunwayHarness.State(folder);
        Assert.Equal("pronto", state.GetProperty("Estado").GetString());
        Assert.Contains("montagem", state.GetProperty("Mensagem").GetString());
        Assert.True(File.Exists(Path.Combine(folder, "resultado", "corte - runway gancho.mp4")));
    }

    [Fact]
    public async Task Without_a_key_nothing_is_sent_but_the_folder_and_guide_exist()
    {
        using var h = new RunwayHarness(connected: false);
        h.Request("sem-chave", "modo: gancho\nprompt: algo");

        await h.CycleAsync();

        Assert.Empty(h.Http.Calls);
        Assert.True(File.Exists(Path.Combine(h.Env.Workspace.Root, RunwayStudio.FolderName, "LEIA-ME.txt")));
    }

    [Fact]
    public async Task Key_is_checked_before_being_stored()
    {
        using var h = new RunwayHarness(connected: false);
        h.Http.RejectKey = true;
        var refused = await h.Auth.SaveKeyAsync("chave-ruim", CancellationToken.None);
        Assert.False(refused.Ok);
        Assert.False(h.Auth.IsConfigured);

        h.Http.RejectKey = false;
        var ok = await h.Auth.SaveKeyAsync("  chave-boa  ", CancellationToken.None);
        Assert.True(ok.Ok);
        Assert.Contains("1000", ok.Message);
        Assert.Equal("chave-boa", h.Secrets.Get(RunwayAuth.KeySecret));
    }

    [Theory]
    [InlineData("prompt: algo", "modo")]
    [InlineData("modo: voar\nprompt: algo", "desconhecido")]
    [InlineData("modo: gancho", "prompt")]
    [InlineData("modo: gancho\nprompt: algo\nduracao: 11", "2 a 10")]
    [InlineData("modo: editar\nprompt: algo\ntrecho: 0-45", "2 a 30")]
    [InlineData("modo: gancho\nprompt: algo\ntrecho: 1-5", "editar")]
    [InlineData("modo: gancho\ncor: azul\nprompt: algo", "chave")]
    public void Invalid_orders_explain_the_problem(string text, string expected)
    {
        var (order, error) = RunwayOrder.Parse(text);
        Assert.Null(order);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void Order_accepts_accents_comments_and_a_prompt_on_several_lines()
    {
        var (order, error) = RunwayOrder.Parse("# meu pedido\nModo: Edição\nprompt: troque o céu\n  por um pôr do sol\ntrecho: 00:12-00:30 # o céu\n");
        Assert.Null(error);
        Assert.Equal(RunwayMode.Editar, order!.Mode);
        Assert.Equal("troque o céu por um pôr do sol", order.Prompt);
        Assert.Equal(12, order.RangeStart);
        Assert.Equal(30, order.RangeEnd);
        Assert.True(order.Splice);
    }

    [Theory]
    [InlineData("gen4_turbo", 3, 15)]
    [InlineData("gen4.5", 5, 60)]
    [InlineData("aleph2", 1.2, 56)]
    [InlineData("aleph2", 18, 504)]
    public void Credit_estimate_follows_the_price_table(string model, double seconds, int credits) =>
        Assert.Equal(credits, RunwayPlan.Estimate(model, seconds));
}
