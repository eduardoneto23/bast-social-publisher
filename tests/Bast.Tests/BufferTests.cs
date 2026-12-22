using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bast.Application;
using Bast.Application.Publishing;
using Bast.Connectors.Buffer;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Bast.Tests;

/// <summary>Cofre de segredos em memória (os testes nunca usam a DPAPI real).</summary>
public sealed class MemorySecrets : ISecretStore
{
    public Dictionary<string, string> Values { get; } = [];
    public string? Get(string key) => Values.GetValueOrDefault(key);
    public void Set(string key, string value) => Values[key] = value;
    public void Delete(string key) => Values.Remove(key);
    public bool Exists(string key) => Values.ContainsKey(key);
}

/// <summary>Link público falso: registra o que foi aberto e fechado.</summary>
public sealed class FakeShare : IPublicFileShare
{
    public HashSet<Guid> Open { get; } = [];
    public int Opened { get; private set; }

    public Task<PublicFileShareResult> ShareAsync(Guid key, string filePath, CancellationToken ct)
    {
        Opened++;
        Open.Add(key);
        return Task.FromResult(PublicFileShareResult.Opened($"https://tunel.exemplo/{key:N}/video.mp4"));
    }

    public Task StopAsync(Guid key)
    {
        Open.Remove(key);
        return Task.CompletedTask;
    }
}

public enum CreateMode
{
    Normal,
    /// <summary>O Buffer cria o post e a conexão cai antes da resposta.</summary>
    DropAfterCreate,
    /// <summary>O Buffer cria o post e a resposta não chega no prazo.</summary>
    TimeoutAfterCreate,
    /// <summary>O pedido estoura o prazo e o Buffer NÃO criou nada.</summary>
    TimeoutWithoutCreate,
    ConnectionRefused,
    Http503,
    RateLimited,
    Unauthorized,
    InvalidInput,
    /// <summary>Uma vez: o Buffer não consegue ler o vídeo pelo link (não cria o post). Depois volta ao normal.</summary>
    UnreadableUrlOnce,
    /// <summary>O Buffer cria o post e o serviço é parado no meio do pedido.</summary>
    StopServiceAfterCreate,
    /// <summary>O Buffer recusa (sem criar o post) todo pedido que escolhe o quadro da capa.</summary>
    CoverRejected,
}

/// <summary>Busca do quadro da capa falsa: devolve o momento configurado e registra as imagens comparadas.</summary>
public sealed class FakeCoverFinder : ICoverFrameFinder
{
    public TimeSpan? Offset { get; set; }
    public List<string> Images { get; } = [];

    public Task<TimeSpan?> FindAsync(string videoPath, string imagePath, CancellationToken ct)
    {
        Images.Add(imagePath);
        return Task.FromResult(Offset);
    }
}

/// <summary>Servidor GraphQL do Buffer simulado, com os formatos da documentação oficial.</summary>
public sealed class FakeBuffer(TimeProvider time) : HttpMessageHandler
{
    public sealed class FakePost
    {
        public string Id = "";
        public string ChannelId = "";
        public string Text = "";
        public string Status = "scheduled";
        public string SchedulingType = "automatic";
        public string? NotificationStatus;
        public string? Error;
        public DateTime CreatedAt;
        public string? VideoUrl;
    }

    public CreateMode Create { get; set; } = CreateMode.Normal;
    public string InstagramType { get; set; } = "business";
    public bool PostQueryUnexpected { get; set; }
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;
    public CancellationTokenSource? ServiceStop { get; set; }
    public List<FakePost> Posts { get; } = [];
    public int CreateRequests { get; private set; }
    public List<string> AuthHeaders { get; } = [];
    public List<string> Bodies { get; } = [];
    /// <summary>thumbnailOffset de cada pedido de criação (nulo = sem quadro de capa).</summary>
    public List<int?> CoverOffsets { get; } = [];

    /// <summary>Status atribuído aos posts novos.</summary>
    public string NewPostStatus { get; set; } = "scheduled";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        AuthHeaders.Add(request.Headers.Authorization?.ToString() ?? "");
        var body = await request.Content!.ReadAsStringAsync(ct);
        Bodies.Add(body);
        var json = JsonNode.Parse(body)!;
        var query = json["query"]!.GetValue<string>();
        var variables = json["variables"];
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, CancellationToken.None);

        if (query.Contains("organizations")) return Ok("""{"data":{"account":{"organizations":[{"id":"org-1","name":"Bast"}]}}}""");
        if (query.Contains("channels(")) return Ok(ChannelsJson());
        if (query.Contains("createPost")) return CreatePost(variables!["input"]!, ct);
        if (query.Contains("posts(")) return FindPosts(variables!["input"]!);
        if (query.Contains("post(")) return GetPost(variables!["input"]!["id"]!.GetValue<string>());
        return Ok("""{"errors":[{"message":"consulta desconhecida"}]}""");
    }

    private HttpResponseMessage CreatePost(JsonNode input, CancellationToken ct)
    {
        CreateRequests++;
        var offset = input["assets"]?[0]?["video"]?["metadata"]?["thumbnailOffset"]?.GetValue<int>();
        CoverOffsets.Add(offset);
        if (Create == CreateMode.CoverRejected && offset is not null)
        {
            return Ok("""{"data":{"createPost":{"__typename":"InvalidInputError","message":"Invalid post: thumbnailOffset is out of the video range."}}}""");
        }

        switch (Create)
        {
            case CreateMode.ConnectionRefused:
                throw new HttpRequestException(HttpRequestError.ConnectionError, "conexão recusada");
            case CreateMode.TimeoutWithoutCreate:
                throw new TaskCanceledException("prazo");
            case CreateMode.Http503:
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("indisponível") };
            case CreateMode.RateLimited:
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"errors":[{"message":"Too many requests from this client. Please try again later.","extensions":{"code":"RATE_LIMIT_EXCEEDED","window":"15m"}}]}"""),
                };
                limited.Headers.Add("Retry-After", "120");
                return limited;
            case CreateMode.Unauthorized:
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"errors":[{"message":"Not authorized","extensions":{"code":"UNAUTHORIZED"}}]}""") };
            case CreateMode.InvalidInput:
                return Ok("""{"data":{"createPost":{"__typename":"InvalidInputError","message":"Video is too long for this channel."}}}""");
            case CreateMode.UnreadableUrlOnce:
                Create = CreateMode.Normal;
                return Ok("""{"data":{"createPost":{"__typename":"InvalidInputError","message":"Invalid post: Video could not be read from its URL."}}}""");
        }

        var post = new FakePost
        {
            Id = "post-" + (Posts.Count + 1),
            ChannelId = input["channelId"]!.GetValue<string>(),
            Text = input["text"]!.GetValue<string>(),
            Status = NewPostStatus,
            CreatedAt = time.GetUtcNow().UtcDateTime,
            VideoUrl = input["assets"]?[0]?["video"]?["url"]?.GetValue<string>(),
        };
        Posts.Add(post);

        switch (Create)
        {
            case CreateMode.DropAfterCreate:
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "a conexão caiu");
            case CreateMode.TimeoutAfterCreate:
                throw new TaskCanceledException("prazo");
            case CreateMode.StopServiceAfterCreate:
                ServiceStop!.Cancel();
                throw new OperationCanceledException(ServiceStop.Token);
        }

        return Ok(JsonSerializer.Serialize(new { data = new { createPost = new { __typename = "PostActionSuccess", post = PostJson(post) } } }));
    }

    private HttpResponseMessage GetPost(string id)
    {
        if (PostQueryUnexpected) return Ok("""{"errors":[{"message":"Algo deu errado","extensions":{"code":"UNEXPECTED"}}]}""");
        var post = Posts.FirstOrDefault(p => p.Id == id);
        return post is null
            ? Ok("""{"data":null,"errors":[{"message":"Post not found","extensions":{"code":"NOT_FOUND"}}]}""")
            : Ok(JsonSerializer.Serialize(new { data = new { post = PostJson(post) } }));
    }

    private HttpResponseMessage FindPosts(JsonNode input)
    {
        var channels = input["filter"]!["channelIds"]!.AsArray().Select(c => c!.GetValue<string>()).ToHashSet();
        var start = DateTime.Parse(input["filter"]!["createdAt"]!["start"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var edges = Posts.Where(p => channels.Contains(p.ChannelId) && p.CreatedAt >= start).OrderByDescending(p => p.CreatedAt)
            .Select(p => new { cursor = p.Id, node = PostJson(p) });
        return Ok(JsonSerializer.Serialize(new { data = new { posts = new { edges } } }));
    }

    private static object PostJson(FakePost p) => new
    {
        id = p.Id, text = p.Text, status = p.Status, createdAt = p.CreatedAt.ToString("O"), dueAt = p.CreatedAt.AddMinutes(2).ToString("O"),
        externalLink = p.Status == "sent" ? $"https://rede.exemplo/{p.Id}" : null,
        schedulingType = p.SchedulingType, notificationStatus = p.NotificationStatus,
        error = p.Error is null ? null : new { message = p.Error },
    };

    private string ChannelsJson() => JsonSerializer.Serialize(new
    {
        data = new
        {
            channels = new object[]
            {
                new { id = "ch-tt", name = "bast_tt", displayName = "Bast TikTok", service = "tiktok", type = "account", isDisconnected = false, isLocked = false, isQueuePaused = false, hasActiveMemberDevice = true },
                new { id = "ch-ig", name = "bast_ig", displayName = "Bast Instagram", service = "instagram", type = InstagramType, isDisconnected = false, isLocked = false, isQueuePaused = false, hasActiveMemberDevice = true },
            },
        },
    });

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public FakePost Single() => Assert.Single(Posts);
}

public sealed class FakeHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
}

/// <summary>Motor real + conector Buffer real, falando com o Buffer simulado. TikTok (e opcionalmente Instagram) roteados para o Buffer.</summary>
public sealed class BufferHarness : IDisposable
{
    public const string ApiKey = "chave-de-teste-0000000000";

    public BufferHarness(bool instagram = false, bool connect = true, Action<ProviderSettings>? configure = null)
    {
        Buffer = new FakeBuffer(Env.Time);
        Client = new BufferClient(new FakeHttpFactory(Buffer), Options.Create(new BufferOptions()));
        using (var db = Env.DbFactory.CreateDbContext())
        {
            db.ScheduleSettings.Add(new ScheduleSettings
            {
                Mode = ScheduleMode.Automatic,
                PlatformsMask = instagram ? ScheduleSettings.MaskOf(Platform.TikTok, Platform.Instagram) : ScheduleSettings.MaskOf(Platform.TikTok),
                UpdatedAtUtc = Env.Time.GetUtcNow().UtcDateTime,
            });
            var settings = new ProviderSettings
            {
                TikTokProvider = ProviderNames.Buffer,
                InstagramProvider = instagram ? ProviderNames.Buffer : ProviderNames.Meta,
                JitterPercent = 0,
                UpdatedAtUtc = Env.Time.GetUtcNow().UtcDateTime,
            };
            configure?.Invoke(settings);
            db.ProviderSettings.Add(settings);
            db.SaveChanges();
        }

        Telegram = new ScriptedConnector(Platform.TikTok);
        Meta = new ScriptedConnector(Platform.Instagram);
        NewEngine();
        if (connect) Assert.Null(Auth.ConnectAsync(ApiKey, default).GetAwaiter().GetResult());
    }

    public TestEnvironment Env { get; } = new();
    public FakeBuffer Buffer { get; }
    public BufferClient Client { get; }
    public MemorySecrets Secrets { get; } = new();
    public FakeShare Share { get; } = new();
    public FakeCoverFinder Covers { get; } = new();
    public ProviderRouting Routing { get; private set; } = null!;
    public ProviderReliability Reliability { get; private set; } = null!;
    public BufferAuth Auth { get; private set; } = null!;
    public ScriptedConnector Telegram { get; }
    public ScriptedConnector Meta { get; }
    public PublishingEngine Engine { get; private set; } = null!;
    public SchedulingService Scheduling { get; private set; } = null!;
    public QueueCommands Commands { get; private set; } = null!;

    /// <summary>Novo processo (reinício do serviço): mesmo banco, mesmos segredos, objetos novos.</summary>
    public PublishingEngine NewEngine()
    {
        Routing = new ProviderRouting();
        Reliability = new ProviderReliability(Env.DbFactory, Env.Time, Routing);
        Auth = new BufferAuth(Secrets, Client, Env.Time, Reliability);
        var connectors = new IPlatformConnector[]
        {
            new BufferConnector(Platform.TikTok, Auth, Client, Routing, Options.Create(new BufferOptions()), Env.Time, Share, covers: Covers),
            new BufferConnector(Platform.Instagram, Auth, Client, Routing, Options.Create(new BufferOptions()), Env.Time, Share, covers: Covers),
            Telegram, Meta,
        };
        var registry = new ConnectorRegistry(connectors, new BastOptions(), Routing);
        // O roteamento vem do banco (como no serviço) antes do primeiro agendamento.
        Reliability.LoadSettingsAsync(default).GetAwaiter().GetResult();
        Scheduling = new SchedulingService(Env.DbFactory, registry, Env.Time, NullLogger<SchedulingService>.Instance);
        Commands = new QueueCommands(Env.DbFactory, Scheduling, Env.Time);
        var folders = new FolderSync(Env.DbFactory, Env.Workspace, Env.Time, NullLogger<FolderSync>.Instance);
        Engine = new PublishingEngine(Env.DbFactory, registry, Scheduling, folders, Env.Workspace, Env.Time, NullLogger<PublishingEngine>.Instance, Reliability);
        return Engine;
    }

    public Task ImportAndScheduleAsync(params string[] names) => ImportAndScheduleAsync(null, names);

    /// <param name="prepare">Mexe na pasta antes da importação (ex.: põe a thumbnail).</param>
    public async Task ImportAndScheduleAsync(Action<string>? prepare, params string[] names)
    {
        foreach (var name in names)
        {
            var folder = Env.CreateFolder(name, videoContent: "conteudo-" + name, caption: $"TÍTULO {name}\nLegenda do {name} 🎮\n#Bast");
            prepare?.Invoke(folder);
            var outcome = await Env.Service.ProcessFolderAsync(folder, default);
            Assert.Equal(Bast.Application.Import.ImportOutcome.Imported, outcome);
        }

        await CycleAsync();
    }

    public Task CycleAsync(CancellationToken ct = default) => Engine.RunCycleAsync(ct);

    public void SetTime(DateTime utc) => Env.Time.Advance(utc - Env.Time.GetUtcNow().UtcDateTime);

    public void Advance(TimeSpan by) => Env.Time.Advance(by);

    /// <summary>Avança o relógio e roda um ciclo, n vezes.</summary>
    public async Task RunAsync(int cycles, TimeSpan step)
    {
        for (var i = 0; i < cycles; i++)
        {
            Advance(step);
            await CycleAsync();
        }
    }

    public Publication Publication(string name, Platform platform = Platform.TikTok)
    {
        using var db = Env.DbFactory.CreateDbContext();
        return db.Publications.AsNoTracking().Include(p => p.Video).Single(p => p.Video!.FolderName == name && p.Platform == platform);
    }

    public List<PublishingEvent> Events(PublishingEventKind kind)
    {
        using var db = Env.DbFactory.CreateDbContext();
        return db.PublishingEvents.AsNoTracking().Where(e => e.Kind == kind).ToList();
    }

    public List<Notification> Alerts()
    {
        using var db = Env.DbFactory.CreateDbContext();
        return db.Notifications.AsNoTracking().Where(n => n.Kind == NotificationKind.ProviderAlert).ToList();
    }

    public void Dispose() => Env.Dispose();
}

public class BufferTests
{
    private static DateTime Slot => EngineHarness.Local(14, 10);

    [Fact]
    public async Task Accepted_and_confirmed_post_is_published_once_through_buffer()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);

        await h.CycleAsync();
        var queued = h.Publication("Video 1");
        Assert.Equal(PublicationState.ProviderQueued, queued.State);
        Assert.Equal(ProviderNames.Buffer, queued.Provider);
        Assert.Equal("buffer-post:post-1", queued.ExternalId);
        Assert.NotNull(queued.SubmittedAtUtc);
        Assert.Contains(queued.Id, h.Share.Open); // o link fica aberto até o Buffer buscar e publicar
        Assert.Equal("https://tunel.exemplo/" + queued.Id.ToString("N") + "/video.mp4", h.Buffer.Single().VideoUrl);

        // Várias consultas enquanto o Buffer não publica: nenhum post novo.
        await h.RunAsync(5, TimeSpan.FromMinutes(2));
        Assert.Equal(1, h.Buffer.CreateRequests);

        h.Buffer.Single().Status = "sent";
        await h.RunAsync(2, TimeSpan.FromMinutes(2));

        var published = h.Publication("Video 1");
        Assert.Equal(PublicationState.Published, published.State);
        Assert.Equal("https://rede.exemplo/post-1", published.ExternalUrl);
        Assert.Equal(1, h.Buffer.CreateRequests);
        Assert.Single(h.Buffer.Posts);
        Assert.DoesNotContain(published.Id, h.Share.Open);
        Assert.Empty(h.Telegram.PublishCalls); // nunca pelo outro provedor
        Assert.All(h.Buffer.AuthHeaders, a => Assert.Equal("Bearer " + BufferHarness.ApiKey, a));
    }

    [Fact]
    public async Task Connection_dropped_after_buffer_accepted_is_reconciled_without_a_second_post()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.Buffer.Create = CreateMode.DropAfterCreate;
        h.SetTime(Slot);

        await h.CycleAsync();
        Assert.Equal(PublicationState.Unknown, h.Publication("Video 1").State);
        Assert.StartsWith("buffer-creating:", h.Publication("Video 1").ExternalId);

        h.Buffer.Create = CreateMode.Normal;
        await h.RunAsync(1, TimeSpan.FromMinutes(1));

        var adopted = h.Publication("Video 1");
        Assert.Equal(PublicationState.ProviderQueued, adopted.State);
        Assert.Equal("buffer-post:post-1", adopted.ExternalId);
        Assert.Equal(1, h.Buffer.CreateRequests);

        h.Buffer.Single().Status = "sent";
        await h.RunAsync(2, TimeSpan.FromMinutes(2));
        Assert.Equal(PublicationState.Published, h.Publication("Video 1").State);
        Assert.Single(h.Buffer.Posts);
        Assert.Contains(h.Events(PublishingEventKind.ReconciliationResolved), e => e.Provider == ProviderNames.Buffer);
    }

    [Fact]
    public async Task Timeout_on_creation_never_creates_again_and_blocks_when_absence_is_confirmed()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.Buffer.Create = CreateMode.TimeoutWithoutCreate;
        h.SetTime(Slot);

        await h.CycleAsync();
        Assert.Equal(PublicationState.Unknown, h.Publication("Video 1").State);

        h.Buffer.Create = CreateMode.Normal;
        // Uma hora de ciclos: procura o post, confirma a ausência duas vezes e bloqueia. Nunca recria.
        await h.RunAsync(60, TimeSpan.FromMinutes(1));

        var blocked = h.Publication("Video 1");
        Assert.Equal(PublicationState.NeedsReconciliation, blocked.State);
        Assert.Equal(1, h.Buffer.CreateRequests);
        Assert.Empty(h.Buffer.Posts);
        Assert.Contains(h.Alerts(), a => a.Text.Contains("Reenvio bloqueado"));
        Assert.Single(h.Events(PublishingEventKind.RetryBlocked));

        // O usuário confere e diz que não saiu: libera "Tentar de novo", que cria um único post.
        var commands = new ReconciliationCommands(h.Env.DbFactory, h.Env.Time, h.Reliability);
        Assert.True((await commands.ResolveAsync(blocked.Id, ReconciliationCommands.Resolution.NotPublished, null, default)).Ok);
        await h.CycleAsync();
        Assert.Equal(1, await h.Commands.RetryFailedAsync(blocked.VideoId, default));
        await h.CycleAsync();
        Assert.Equal(2, h.Buffer.CreateRequests);
        Assert.Single(h.Buffer.Posts);
        Assert.Equal(PublicationState.ProviderQueued, h.Publication("Video 1").State);
    }

    [Fact]
    public async Task Timeout_after_buffer_created_the_post_is_adopted_not_duplicated()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.Buffer.Create = CreateMode.TimeoutAfterCreate;
        h.SetTime(Slot);
        await h.CycleAsync();
        h.Buffer.Create = CreateMode.Normal;

        await h.RunAsync(3, TimeSpan.FromMinutes(1));

        Assert.Equal(PublicationState.ProviderQueued, h.Publication("Video 1").State);
        Assert.Equal(1, h.Buffer.CreateRequests);
        Assert.Single(h.Buffer.Posts);
    }

    [Fact]
    public async Task Optional_auto_resend_only_after_two_spaced_checks_confirm_absence()
    {
        using var h = new BufferHarness(configure: s => s.BufferAutoResendAfterVerifiedAbsence = true);
        await h.ImportAndScheduleAsync("Video 1");
        h.Buffer.Create = CreateMode.TimeoutWithoutCreate;
        h.SetTime(Slot);
        await h.CycleAsync();
        h.Buffer.Create = CreateMode.Normal;

        // Antes da confirmação dupla (2 min + 5 min), nada é recriado.
        await h.RunAsync(5, TimeSpan.FromMinutes(1));
        Assert.Equal(1, h.Buffer.CreateRequests);

        await h.RunAsync(20, TimeSpan.FromMinutes(1));
        Assert.Equal(2, h.Buffer.CreateRequests);
        Assert.Single(h.Buffer.Posts);
        Assert.Equal(PublicationState.ProviderQueued, h.Publication("Video 1").State);
    }

    [Fact]
    public async Task Long_processing_at_buffer_is_only_polled_and_alerts_once_when_stuck()
    {
        using var h = new BufferHarness(configure: s => s.ReconcileMaxHours = 2);
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        await h.RunAsync(90, TimeSpan.FromMinutes(2)); // 3 horas em "sending"
        h.Buffer.Single().Status = "sending";
        await h.RunAsync(10, TimeSpan.FromMinutes(2));

        var stuck = h.Publication("Video 1");
        Assert.Equal(PublicationState.ProviderQueued, stuck.State);
        Assert.Equal("sending", stuck.ProviderStatus);
        Assert.Equal(1, h.Buffer.CreateRequests);
        Assert.Single(h.Alerts(), a => a.Text.Contains("Parado no Buffer"));

        h.Buffer.Single().Status = "sent";
        await h.RunAsync(2, TimeSpan.FromMinutes(15));
        Assert.Equal(PublicationState.Published, h.Publication("Video 1").State);
    }

    [Fact]
    public async Task Buffer_publishing_error_is_a_permanent_failure_without_retry()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        var post = h.Buffer.Single();
        post.Status = "error";
        post.Error = "TikTok rejected the video";
        await h.RunAsync(1, TimeSpan.FromMinutes(2));

        var failed = h.Publication("Video 1");
        Assert.Equal(PublicationState.Failed, failed.State);
        Assert.Contains("TikTok rejected the video", failed.LastError);
        Assert.Equal("buffer-failed:post-1", failed.ExternalId);
        Assert.DoesNotContain(failed.Id, h.Share.Open);
        Assert.Contains(h.Alerts(), a => a.Text.Contains("Falha definitiva"));

        await h.RunAsync(10, TimeSpan.FromHours(1));
        Assert.Equal(1, h.Buffer.CreateRequests);
    }

    [Fact]
    public async Task Generic_buffer_error_is_not_counted_as_invalid_content_and_is_never_resent()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        var post = h.Buffer.Single();
        post.Status = "error";
        post.Error = "An unknown error has occurred. Please retry the post again, and get in touch if this persists.";
        await h.RunAsync(1, TimeSpan.FromMinutes(2));

        var failed = h.Publication("Video 1");
        Assert.Equal(PublicationState.Failed, failed.State);
        Assert.Equal(nameof(ErrorCategory.Transient), failed.ErrorCategory);
        Assert.Contains("Erro genérico do Buffer", failed.LastError);
        Assert.Contains("Nada foi publicado", failed.LastError);

        await h.RunAsync(10, TimeSpan.FromHours(1));
        Assert.Equal(1, h.Buffer.CreateRequests);
    }

    [Theory]
    [InlineData(null, ErrorCategory.Transient)]
    [InlineData("An unknown error has occurred. Please retry the post again, and get in touch if this persists.", ErrorCategory.Transient)]
    [InlineData("TikTok rejected the video", ErrorCategory.MediaRejected)]
    [InlineData("We couldn't fetch the media from the URL", ErrorCategory.MediaRejected)]
    [InlineData("Caption is too long", ErrorCategory.InvalidContent)]
    [InlineData("This content violates the community policy", ErrorCategory.InvalidContent)]
    public void Buffer_error_message_gets_its_category(string? message, ErrorCategory expected) =>
        Assert.Equal(expected, BufferConnector.ClassifyProviderError(message));

    [Fact]
    public void Video_is_compacted_for_the_buffer_only_above_the_network_limit()
    {
        var options = new BufferOptions();
        const long mb = 1048576L;
        Assert.True(BufferConnector.ShouldCompact(Platform.TikTok, 120 * mb, options));
        Assert.False(BufferConnector.ShouldCompact(Platform.TikTok, 40 * mb, options));
        Assert.False(BufferConnector.ShouldCompact(Platform.Instagram, 80 * mb, options));
        Assert.True(BufferConnector.ShouldCompact(Platform.Instagram, 120 * mb, options));
        Assert.False(BufferConnector.ShouldCompact(Platform.YouTube, 900 * mb, options));
        Assert.False(BufferConnector.ShouldCompact(Platform.TikTok, 900 * mb, new BufferOptions { TikTokCompactAboveMb = 0 }));
    }

    [Fact]
    public async Task Unreadable_video_url_is_retried_once_safely_and_then_published()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.Buffer.Create = CreateMode.UnreadableUrlOnce;
        h.SetTime(Slot);
        await h.CycleAsync();

        var waiting = h.Publication("Video 1");
        Assert.Equal(PublicationState.RetryWait, waiting.State);
        Assert.Equal(nameof(ErrorCategory.Transient), waiting.ErrorCategory);
        Assert.Equal("", waiting.ExternalId);
        Assert.Contains(waiting.Id, h.Share.Open); // o mesmo link fica aberto para a nova tentativa
        Assert.Empty(h.Buffer.Posts);

        await h.RunAsync(3, TimeSpan.FromMinutes(2));
        var queued = h.Publication("Video 1");
        Assert.Equal(PublicationState.ProviderQueued, queued.State);
        Assert.Equal(2, h.Buffer.CreateRequests);
        Assert.Single(h.Buffer.Posts);
    }

    [Fact]
    public async Task Invalid_input_fails_at_once_and_nothing_stays_pending()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.Buffer.Create = CreateMode.InvalidInput;
        h.SetTime(Slot);
        await h.CycleAsync();

        var failed = h.Publication("Video 1");
        Assert.Equal(PublicationState.Failed, failed.State);
        Assert.Equal(nameof(ErrorCategory.InvalidContent), failed.ErrorCategory);
        Assert.Equal("", failed.ExternalId);
        Assert.Empty(h.Share.Open);
        await h.RunAsync(5, TimeSpan.FromHours(1));
        Assert.Equal(1, h.Buffer.CreateRequests);
    }

    [Fact]
    public async Task Auth_error_stops_sending_without_spending_attempts_and_alerts()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.Buffer.Create = CreateMode.Unauthorized;
        h.SetTime(Slot);
        await h.CycleAsync();

        var waiting = h.Publication("Video 1");
        Assert.Equal(PublicationState.RetryWait, waiting.State);
        Assert.Equal(0, waiting.AttemptCount);
        Assert.True(h.Auth.Status.NeedsReauth);
        Assert.False(h.Auth.IsConnected);

        await h.RunAsync(12, TimeSpan.FromMinutes(5));
        Assert.Equal(1, h.Buffer.CreateRequests); // sem chave válida, nada mais é pedido
        Assert.Empty(h.Telegram.PublishCalls);   // e nada vai pelo Telegram no lugar
        Assert.Contains(h.Alerts(), a => a.Text.Contains("Buffer desconectado"));
    }

    [Fact]
    public async Task Rate_limit_waits_retry_after_without_spending_attempts()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.Buffer.Create = CreateMode.RateLimited;
        h.SetTime(Slot);
        await h.CycleAsync();

        var waiting = h.Publication("Video 1");
        Assert.Equal(PublicationState.RetryWait, waiting.State);
        Assert.Equal(0, waiting.AttemptCount);
        Assert.Equal(nameof(ErrorCategory.RateLimited), waiting.ErrorCategory);
        Assert.Equal(Slot + TimeSpan.FromSeconds(120), waiting.NextRetryAtUtc);
        Assert.Equal("", waiting.ExternalId);

        h.Buffer.Create = CreateMode.Normal;
        h.Advance(TimeSpan.FromSeconds(100));
        await h.CycleAsync();
        Assert.Equal(1, h.Buffer.CreateRequests);

        h.Advance(TimeSpan.FromSeconds(30));
        await h.CycleAsync();
        Assert.Equal(2, h.Buffer.CreateRequests);
        Assert.Single(h.Buffer.Posts);
        Assert.Equal(PublicationState.ProviderQueued, h.Publication("Video 1").State);
    }

    [Fact]
    public async Task Service_restart_in_the_middle_of_creation_reconciles_instead_of_resending()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);
        using var stop = new CancellationTokenSource();
        h.Buffer.ServiceStop = stop;
        h.Buffer.Create = CreateMode.StopServiceAfterCreate;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.CycleAsync(stop.Token));
        Assert.Equal(PublicationState.Uploading, h.Publication("Video 1").State);

        // Novo processo: a reinicialização encontra UPLOADING e trata como incerto.
        h.Buffer.Create = CreateMode.Normal;
        h.NewEngine();
        await h.Engine.RecoverAsync(default);
        Assert.Equal(PublicationState.Unknown, h.Publication("Video 1").State);

        await h.RunAsync(2, TimeSpan.FromMinutes(1));
        Assert.Equal(PublicationState.ProviderQueued, h.Publication("Video 1").State);
        Assert.Equal(1, h.Buffer.CreateRequests);
        Assert.Single(h.Buffer.Posts);
    }

    [Fact]
    public async Task Two_cycles_at_the_same_time_never_send_the_same_publication_twice()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);
        h.Buffer.Delay = TimeSpan.FromMilliseconds(300);

        // Mesmo processo (trava de ciclo) e dois processos sobre o mesmo banco (reserva com controle de versão).
        var other = h.Engine;
        var second = h.NewEngine();
        await Task.WhenAll(other.RunCycleAsync(default), other.RunCycleAsync(default), second.RunCycleAsync(default));

        Assert.Equal(1, h.Buffer.CreateRequests);
        Assert.Single(h.Buffer.Posts);
        Assert.Equal(PublicationState.ProviderQueued, h.Publication("Video 1").State);
    }

    [Fact]
    public async Task Unknown_status_from_buffer_keeps_polling_and_counts_monitoring_failures_not_publish_failures()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        h.Buffer.PostQueryUnexpected = true;
        await h.RunAsync(20, TimeSpan.FromMinutes(2));

        var p = h.Publication("Video 1");
        Assert.Equal(PublicationState.ProviderQueued, p.State);
        Assert.Equal(1, h.Buffer.CreateRequests);
        Assert.NotEmpty(h.Events(PublishingEventKind.MonitoringFailed));

        var metrics = await new PublishingMetrics(h.Env.DbFactory).ComputeAsync(null, default);
        var tiktok = Assert.Single(metrics, m => m.Platform == Platform.TikTok);
        Assert.Equal(0, tiktok.Failed);
        Assert.Equal(1, tiktok.Pending);
        Assert.Equal(0, tiktok.Confirmed); // pendente não é sucesso
        Assert.True(tiktok.MonitoringFailures >= 1);
    }

    [Fact]
    public async Task Retry_with_a_previous_post_still_pending_only_checks_and_records_the_prevented_duplicate()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        // Força o cenário perigoso: a publicação volta a aguardar nova tentativa com o post ainda pendente no Buffer.
        using (var db = h.Env.DbFactory.CreateDbContext())
        {
            var publication = db.Publications.Single(p => p.Platform == Platform.TikTok);
            publication.TransitionTo(PublicationState.Unknown, h.Env.Time.GetUtcNow().UtcDateTime);
            publication.TransitionTo(PublicationState.RetryWait, h.Env.Time.GetUtcNow().UtcDateTime);
            publication.NextRetryAtUtc = h.Env.Time.GetUtcNow().UtcDateTime;
            db.SaveChanges();
        }

        await h.CycleAsync();

        Assert.Equal(1, h.Buffer.CreateRequests);
        Assert.Single(h.Events(PublishingEventKind.DuplicatePrevented));
        Assert.Equal(PublicationState.ProviderQueued, h.Publication("Video 1").State);
        Assert.Contains(h.Alerts(), a => a.Text.Contains("Possível duplicidade evitada"));
    }

    [Fact]
    public async Task Circuit_breaker_suspends_the_provider_after_repeated_failures_and_never_falls_back()
    {
        using var h = new BufferHarness(configure: s => { s.BreakerFailureThreshold = 3; s.BreakerCooldownMinutes = 300; });
        await h.ImportAndScheduleAsync("Video 1", "Video 2", "Video 3", "Video 4");
        h.Buffer.Create = CreateMode.Http503;

        foreach (var name in new[] { "Video 1", "Video 2", "Video 3" })
        {
            h.SetTime(h.Publication(name).ScheduledAtUtc!.Value);
            await h.CycleAsync();
            Assert.Equal(PublicationState.Unknown, h.Publication(name).State); // 503 não prova nada: reconcilia, não reenvia
        }

        var health = await h.Reliability.GetHealthAsync(ProviderNames.Buffer, default);
        Assert.Equal(CircuitState.Open, health.Circuit);
        Assert.Contains(h.Alerts(), a => a.Text.Contains("envios suspensos"));

        h.SetTime(h.Publication("Video 4").ScheduledAtUtc!.Value);
        await h.CycleAsync();
        var held = h.Publication("Video 4");
        Assert.Equal(PublicationState.Scheduled, held.State);
        Assert.Contains("disjuntor", held.LastError);
        Assert.Equal(3, h.Buffer.CreateRequests);
        Assert.Empty(h.Telegram.PublishCalls);

        // Fim da pausa: um único envio de teste; deu certo, o disjuntor fecha.
        h.Buffer.Create = CreateMode.Normal;
        h.Advance(TimeSpan.FromMinutes(61)); // 18:00 + 5 h = 23:00
        await h.CycleAsync();
        Assert.Equal(4, h.Buffer.CreateRequests);
        Assert.Equal(CircuitState.Closed, (await h.Reliability.GetHealthAsync(ProviderNames.Buffer, default)).Circuit);
    }

    [Fact]
    public async Task Disconnected_buffer_holds_the_network_and_does_not_switch_to_telegram()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.Auth.Disconnect();
        h.SetTime(Slot);

        await h.RunAsync(6, TimeSpan.FromMinutes(5));

        var waiting = h.Publication("Video 1");
        Assert.Equal(PublicationState.Scheduled, waiting.State);
        Assert.Contains("Buffer não está conectado", waiting.LastError);
        Assert.Equal(0, h.Buffer.CreateRequests);
        Assert.Empty(h.Telegram.PublishCalls);
    }

    [Fact]
    public async Task Channel_without_automatic_publishing_requires_manual_action_and_creates_nothing()
    {
        using var h = new BufferHarness(instagram: true, connect: false);
        h.Buffer.InstagramType = "profile"; // perfil pessoal: só lembrete (documentação oficial)
        Assert.Null(await h.Auth.ConnectAsync(BufferHarness.ApiKey, default));
        Assert.Equal("somente_lembrete", h.Auth.ChannelFor(Platform.Instagram)!.Eligibility);

        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        var manual = h.Publication("Video 1", Platform.Instagram);
        Assert.Equal(PublicationState.ManualRequired, manual.State);
        Assert.Equal(1, h.Buffer.CreateRequests); // só o TikTok
        Assert.DoesNotContain(h.Buffer.Posts, p => p.ChannelId == "ch-ig");
        Assert.Contains(h.Alerts(), a => a.Text.Contains("Ação manual"));
        Assert.Single(h.Events(PublishingEventKind.ManualActionRequired));

        await h.RunAsync(6, TimeSpan.FromMinutes(30));
        Assert.Equal(PublicationState.ManualRequired, h.Publication("Video 1", Platform.Instagram).State);
        Assert.Empty(h.Meta.PublishCalls);

        var commands = new ReconciliationCommands(h.Env.DbFactory, h.Env.Time, h.Reliability);
        Assert.True((await commands.ResolveAsync(manual.Id, ReconciliationCommands.Resolution.Published, "https://instagram.exemplo/p/1", default)).Ok);
        Assert.Equal(PublicationState.Published, h.Publication("Video 1", Platform.Instagram).State);
    }

    [Fact]
    public async Task Post_waiting_for_approval_is_manual_action_and_then_confirmed()
    {
        using var h = new BufferHarness();
        h.Buffer.NewPostStatus = "needs_approval";
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        Assert.Equal(PublicationState.ManualRequired, h.Publication("Video 1").State);
        h.Buffer.Single().Status = "sent";
        await h.RunAsync(1, TimeSpan.FromMinutes(10));
        Assert.Equal(PublicationState.Published, h.Publication("Video 1").State);
        Assert.Equal(1, h.Buffer.CreateRequests);
    }

    [Fact]
    public async Task Post_deleted_at_buffer_blocks_instead_of_resending()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        h.Buffer.Posts.Clear();
        await h.RunAsync(3, TimeSpan.FromMinutes(2));

        Assert.Equal(PublicationState.NeedsReconciliation, h.Publication("Video 1").State);
        Assert.Equal(1, h.Buffer.CreateRequests);
    }

    [Fact]
    public async Task Connection_refused_before_sending_is_a_safe_retry()
    {
        using var h = new BufferHarness();
        await h.ImportAndScheduleAsync("Video 1");
        h.Buffer.Create = CreateMode.ConnectionRefused;
        h.SetTime(Slot);
        await h.CycleAsync();

        var waiting = h.Publication("Video 1");
        Assert.Equal(PublicationState.RetryWait, waiting.State);
        Assert.Equal("", waiting.ExternalId);

        h.Buffer.Create = CreateMode.Normal;
        await h.RunAsync(1, TimeSpan.FromMinutes(3));
        Assert.Equal(PublicationState.ProviderQueued, h.Publication("Video 1").State);
        Assert.Single(h.Buffer.Posts);
    }

    private static void WithThumbnail(string folder) => File.WriteAllBytes(Path.Combine(folder, "thumbnail.jpg"), [0xFF, 0xD8, 0xFF, 0xD9]);

    private static JsonNode CreateInput(BufferHarness h, string channel) =>
        JsonNode.Parse(h.Buffer.Bodies.Last(b => b.Contains("createPost") && b.Contains(channel)))!["variables"]!["input"]!;

    [Fact]
    public async Task Cover_goes_as_the_video_frame_closest_to_the_thumbnail_on_tiktok_and_instagram()
    {
        using var h = new BufferHarness(instagram: true);
        h.Covers.Offset = TimeSpan.FromMilliseconds(3250);
        await h.ImportAndScheduleAsync(WithThumbnail, "Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        foreach (var channel in new[] { "ch-tt", "ch-ig" })
        {
            var video = CreateInput(h, channel)["assets"]![0]!["video"]!;
            Assert.Equal(3250, video["metadata"]!["thumbnailOffset"]!.GetValue<int>());
            Assert.Null(video["thumbnailUrl"]); // a API recusa imagem de capa em vídeo
        }

        Assert.All(h.Covers.Images, i => Assert.Equal("thumbnail.jpg", Path.GetFileName(i)));
        Assert.Equal(2, h.Buffer.Posts.Count);
        Assert.Null(h.Publication("Video 1").Warning);
        Assert.Null(h.Publication("Video 1", Platform.Instagram).Warning);
    }

    [Fact]
    public async Task Reference_image_of_the_folder_is_preferred_to_find_the_cover_frame()
    {
        using var h = new BufferHarness();
        h.Covers.Offset = TimeSpan.FromSeconds(2);
        await h.ImportAndScheduleAsync(f =>
        {
            WithThumbnail(f);
            File.WriteAllBytes(Path.Combine(f, "referencia.png"), [0x89, 0x50, 0x4E, 0x47]);
        }, "Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        Assert.Equal("referencia.png", Path.GetFileName(Assert.Single(h.Covers.Images)));
        Assert.Equal(2000, CreateInput(h, "ch-tt")["assets"]![0]!["video"]!["metadata"]!["thumbnailOffset"]!.GetValue<int>());
    }

    [Fact]
    public async Task Without_thumbnail_or_frame_the_video_goes_alone_with_the_automatic_cover()
    {
        using var h = new BufferHarness();
        h.Covers.Offset = TimeSpan.FromSeconds(1);
        await h.ImportAndScheduleAsync("Sem capa");
        h.SetTime(Slot);
        await h.CycleAsync();

        Assert.Empty(h.Covers.Images); // sem imagem na pasta: nem procura
        Assert.Null(CreateInput(h, "ch-tt")["assets"]![0]!["video"]!["metadata"]);

        using var h2 = new BufferHarness();
        h2.Covers.Offset = null; // ffmpeg ausente ou falhou
        await h2.ImportAndScheduleAsync(WithThumbnail, "Quadro não achado");
        h2.SetTime(Slot);
        await h2.CycleAsync();

        Assert.Single(h2.Covers.Images);
        Assert.Null(CreateInput(h2, "ch-tt")["assets"]![0]!["video"]!["metadata"]);
        h2.Buffer.Single();
        Assert.Null(h2.Publication("Quadro não achado").Warning);
    }

    [Fact]
    public async Task Cover_refused_by_buffer_is_sent_again_once_without_it_and_recorded_as_warning()
    {
        using var h = new BufferHarness();
        h.Covers.Offset = TimeSpan.FromMilliseconds(4000);
        h.Buffer.Create = CreateMode.CoverRejected;
        await h.ImportAndScheduleAsync(WithThumbnail, "Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        Assert.Equal([4000, null], h.Buffer.CoverOffsets);
        h.Buffer.Single(); // um post só: a recusa não criou nada
        var publication = h.Publication("Video 1");
        Assert.Equal(PublicationState.ProviderQueued, publication.State);
        Assert.Contains("capa não foi aplicada", publication.Warning);
        Assert.Contains("thumbnailOffset", publication.Warning);

        h.Buffer.Single().Status = "sent";
        await h.RunAsync(1, TimeSpan.FromMinutes(3));
        Assert.Equal(PublicationState.Published, h.Publication("Video 1").State);
        Assert.Equal(2, h.Buffer.CreateRequests);
    }

    [Fact]
    public async Task Cover_frame_can_be_turned_off()
    {
        using var h = new BufferHarness();
        var connector = new BufferConnector(Platform.TikTok, h.Auth, h.Client, h.Routing, Options.Create(new BufferOptions { UseCoverFrame = false }),
            h.Env.Time, h.Share, covers: h.Covers);
        h.Covers.Offset = TimeSpan.FromSeconds(1);
        var folder = h.Env.CreateFolder("Desligado");
        WithThumbnail(folder);
        var request = new PublishRequest(Guid.NewGuid(), "k", Path.Combine(folder, "video.mp4"), Path.Combine(folder, "thumbnail.jpg"),
            "Legenda", "Título", null, _ => Task.CompletedTask);

        await connector.PublishAsync(request, default);

        Assert.Empty(h.Covers.Images);
        Assert.Equal([null], h.Buffer.CoverOffsets);
    }

    [Fact]
    public void Best_frame_is_the_one_the_cover_was_taken_from_and_unrelated_art_is_not_trusted()
    {
        const int w = 18, h = 32;
        var random = new Random(7);
        var frames = new byte[6 * w * h];
        random.NextBytes(frames);
        var cover = frames.AsSpan(3 * w * h, w * h).ToArray();
        for (var i = 0; i < cover.Length; i++) cover[i] = (byte)Math.Clamp(cover[i] * 0.8 + 30, 0, 255); // tratamento de cor

        var match = CoverFrame.BestFrame(frames, cover, w, h)!;
        Assert.Equal(3, match.Index);
        Assert.True(match.Confident);

        var art = new byte[w * h];
        random.NextBytes(art); // capa que não sai de nenhuma cena do vídeo
        Assert.False(CoverFrame.BestFrame(frames, art, w, h)!.Confident);
        Assert.Null(CoverFrame.BestFrame([1, 2], cover, w, h)); // nenhum quadro inteiro
    }

    [Fact]
    public async Task Instagram_post_uses_reel_metadata_and_records_the_provider_in_attempts()
    {
        using var h = new BufferHarness(instagram: true);
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(Slot);
        await h.CycleAsync();

        var body = h.Buffer.Bodies.Single(b => b.Contains("createPost") && b.Contains("ch-ig"));
        var input = JsonNode.Parse(body)!["variables"]!["input"]!;
        Assert.Equal("reel", input["metadata"]!["instagram"]!["type"]!.GetValue<string>());
        Assert.True(input["metadata"]!["instagram"]!["shouldShareToFeed"]!.GetValue<bool>());
        Assert.Equal("customScheduled", input["mode"]!.GetValue<string>());
        Assert.Equal("automatic", input["schedulingType"]!.GetValue<string>());
        Assert.DoesNotContain(BufferHarness.ApiKey, body);

        using var db = h.Env.DbFactory.CreateDbContext();
        Assert.All(db.PublicationAttempts.AsNoTracking().ToList(), a => Assert.Equal(ProviderNames.Buffer, a.Provider));
    }

    [Fact]
    public async Task Api_key_is_kept_only_in_the_secret_store_and_never_in_the_status()
    {
        using var h = new BufferHarness();
        var status = JsonSerializer.Serialize(h.Auth.Status);
        Assert.DoesNotContain(BufferHarness.ApiKey, status);
        Assert.Equal(BufferHarness.ApiKey, h.Secrets.Values["buffer.api-key"]);
        Assert.DoesNotContain(BufferHarness.ApiKey, h.Secrets.Values["buffer.connection"]);
        Assert.Equal("ch-tt", h.Auth.Status.TikTokChannelId);
        Assert.Equal("ch-ig", h.Auth.Status.InstagramChannelId);

        h.Auth.Disconnect();
        Assert.Empty(h.Secrets.Values);
    }

    [Fact]
    public async Task Wrong_key_is_not_stored()
    {
        using var h = new BufferHarness(connect: false);
        var auth = new BufferAuth(h.Secrets, new BufferClient(new FakeHttpFactory(new UnauthorizedHandler()), Options.Create(new BufferOptions())), h.Env.Time);
        var error = await auth.ConnectAsync("chave-errada-000000000", default);
        Assert.NotNull(error);
        Assert.Empty(h.Secrets.Values);
    }

    private sealed class UnauthorizedHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"errors":[{"message":"Not authorized","extensions":{"code":"UNAUTHORIZED"}}]}""") });
    }
}

public class ProviderRoutingTests
{
    [Fact]
    public async Task Publication_started_on_meta_stays_on_meta_after_switching_instagram_to_buffer()
    {
        using var h = new BufferHarness(instagram: true, configure: s => s.InstagramProvider = ProviderNames.Meta);
        h.Meta.OnPublish = r => PublishOutcome.Processing("container:c1");
        h.Meta.OnCheck = _ => PublishOutcome.Processing("container:c1");
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(EngineHarness.Local(14, 10));
        await h.CycleAsync();
        Assert.Equal(ProviderNames.Meta, h.Publication("Video 1", Platform.Instagram).Provider);

        Assert.Empty(await h.Reliability.SaveSettingsAsync(s => s.InstagramProvider = ProviderNames.Buffer, default));
        await h.RunAsync(5, TimeSpan.FromMinutes(1));

        Assert.Single(h.Meta.PublishCalls);
        Assert.DoesNotContain(h.Buffer.Posts, p => p.ChannelId == "ch-ig");
        Assert.True(h.Meta.CheckCalls.Count >= 4); // continua sendo acompanhada pela Meta

        h.Meta.OnCheck = _ => PublishOutcome.Published("ig-1", "https://instagram.exemplo/1");
        await h.RunAsync(1, TimeSpan.FromMinutes(1));
        Assert.Equal(PublicationState.Published, h.Publication("Video 1", Platform.Instagram).State);
        Assert.Equal(ProviderNames.Meta, h.Publication("Video 1", Platform.Instagram).Provider);
    }

    [Fact]
    public async Task Failed_publication_retried_by_the_user_moves_to_the_new_provider_only_when_nothing_was_accepted()
    {
        using var h = new BufferHarness(instagram: true, configure: s => s.InstagramProvider = ProviderNames.Meta);
        h.Meta.OnPublish = _ => PublishOutcome.Permanent("Vídeo rejeitado");
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(EngineHarness.Local(14, 10));
        await h.CycleAsync();
        h.Buffer.Single().Status = "sent"; // TikTok sai
        await h.RunAsync(2, TimeSpan.FromMinutes(2));
        var failed = h.Publication("Video 1", Platform.Instagram);
        Assert.Equal(PublicationState.Failed, failed.State);

        Assert.Empty(await h.Reliability.SaveSettingsAsync(s => s.InstagramProvider = ProviderNames.Buffer, default));
        Assert.Equal(1, await h.Commands.RetryFailedAsync(failed.VideoId, default));
        await h.CycleAsync();

        var moved = h.Publication("Video 1", Platform.Instagram);
        Assert.Equal(ProviderNames.Buffer, moved.Provider);
        Assert.Equal(PublicationState.ProviderQueued, moved.State);
        Assert.Single(h.Meta.PublishCalls);
        Assert.Single(h.Events(PublishingEventKind.ProviderSwitched));
    }

    [Fact]
    public async Task Buffer_post_that_ended_in_error_is_retried_on_meta_after_switching_back()
    {
        using var h = new BufferHarness(instagram: true, configure: s => s.InstagramProvider = ProviderNames.Buffer);
        h.Meta.OnPublish = _ => PublishOutcome.Processing("container:c1");
        await h.ImportAndScheduleAsync("Video 1");
        h.SetTime(EngineHarness.Local(14, 10));
        await h.CycleAsync();

        var post = h.Buffer.Posts.Single(p => p.ChannelId == "ch-ig");
        post.Status = "error";
        post.Error = "It looks like there was an issue with the media attached to this post.";
        h.Buffer.Posts.Single(p => p.ChannelId != "ch-ig").Status = "sent";
        await h.RunAsync(2, TimeSpan.FromMinutes(2));
        var failed = h.Publication("Video 1", Platform.Instagram);
        Assert.Equal(PublicationState.Failed, failed.State);
        Assert.StartsWith("buffer-failed:", failed.ExternalId);

        Assert.Empty(await h.Reliability.SaveSettingsAsync(s => s.InstagramProvider = ProviderNames.Meta, default));
        Assert.Equal(1, await h.Commands.RetryFailedAsync(failed.VideoId, default));
        await h.CycleAsync();

        // O post do Buffer terminou em erro sem nada publicado: a nova tentativa vai pela Meta, sem outro post no Buffer.
        var moved = h.Publication("Video 1", Platform.Instagram);
        Assert.Equal(ProviderNames.Meta, moved.Provider);
        Assert.Single(h.Meta.PublishCalls);
        Assert.Single(h.Buffer.Posts, p => p.ChannelId == "ch-ig");
        Assert.Single(h.Events(PublishingEventKind.ProviderSwitched));
    }

    [Fact]
    public async Task Test_post_needs_the_preview_token_and_pins_only_that_publication()
    {
        using var h = new BufferHarness(instagram: true, configure: s => s.InstagramProvider = ProviderNames.Meta);
        await h.ImportAndScheduleAsync("Video 1");
        var registry = new ConnectorRegistry([
            new BufferConnector(Platform.Instagram, h.Auth, h.Client, h.Routing, Options.Create(new BufferOptions()), h.Env.Time, h.Share), h.Meta,
        ], new BastOptions(), h.Routing);
        var test = new TestPublication(h.Env.DbFactory, registry, h.Env.Time);
        var video = h.Publication("Video 1", Platform.Instagram).VideoId;

        Assert.False((await test.ConfirmAsync(video, Platform.Instagram, "inventado", default)).Ok);
        var (preview, problem) = await test.PreviewAsync(video, Platform.Instagram, ProviderNames.Buffer, default);
        Assert.Null(problem);
        Assert.Equal("Video 1", preview!.Folder);
        Assert.Contains("Legenda do Video 1", preview.Caption);
        Assert.Equal(0, h.Buffer.CreateRequests); // a prévia não envia nada

        var (ok, _) = await test.ConfirmAsync(video, Platform.Instagram, preview.ConfirmationToken, default);
        Assert.True(ok);
        Assert.False((await test.ConfirmAsync(video, Platform.Instagram, preview.ConfirmationToken, default)).Ok); // código de uso único

        await h.CycleAsync(); // ainda 09:00: só o Instagram de teste sai, pelo Buffer, sem mexer no horário do vídeo
        var instagram = h.Publication("Video 1", Platform.Instagram);
        Assert.Equal(ProviderNames.Buffer, instagram.Provider);
        Assert.True(instagram.ProviderPinned);
        Assert.Equal(PublicationState.ProviderQueued, instagram.State);
        Assert.Empty(h.Meta.PublishCalls);
        Assert.Equal(PublicationState.Scheduled, h.Publication("Video 1", Platform.TikTok).State);
        Assert.Equal(EngineHarness.Local(14, 10), h.Publication("Video 1", Platform.TikTok).ScheduledAtUtc);
    }
}

public class RetryPolicyTests
{
    private static readonly ProviderSettings Settings = new();

    [Fact]
    public void Exponential_backoff_with_bounded_deterministic_jitter()
    {
        var id = Guid.NewGuid();
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            var decision = RetryPolicy.Decide(ErrorCategory.Transient, attempt, 5, null, id, Settings);
            var baseWait = TimeSpan.FromMinutes(Math.Pow(2, attempt - 1));
            Assert.True(decision.Retry);
            Assert.InRange(decision.Delay, baseWait, baseWait * 1.1);
            Assert.Equal(decision, RetryPolicy.Decide(ErrorCategory.Transient, attempt, 5, null, id, Settings));
        }

        Assert.False(RetryPolicy.Decide(ErrorCategory.Transient, 5, 5, null, id, Settings).Retry);
        var spread = Enumerable.Range(0, 20).Select(_ => RetryPolicy.Decide(ErrorCategory.Transient, 3, 5, null, Guid.NewGuid(), Settings).Delay).Distinct().Count();
        Assert.True(spread > 10); // publicações diferentes não tentam todas no mesmo segundo
    }

    [Fact]
    public void Each_category_has_its_own_rule()
    {
        var id = Guid.NewGuid();
        Assert.False(RetryPolicy.Decide(ErrorCategory.Auth, 1, 5, null, id, Settings).Retry);
        Assert.False(RetryPolicy.Decide(ErrorCategory.Permission, 1, 5, null, id, Settings).Retry);
        Assert.False(RetryPolicy.Decide(ErrorCategory.InvalidContent, 1, 5, null, id, Settings).Retry);
        Assert.False(RetryPolicy.Decide(ErrorCategory.MediaProcessing, 1, 5, null, id, Settings).Retry);
        Assert.False(RetryPolicy.Decide(ErrorCategory.Unknown, 1, 5, null, id, Settings).Retry);

        var limited = RetryPolicy.Decide(ErrorCategory.RateLimited, 4, 5, TimeSpan.FromMinutes(7), id, Settings);
        Assert.True(limited.Retry);
        Assert.False(limited.CountsAttempt);
        Assert.InRange(limited.Delay, TimeSpan.FromMinutes(7), TimeSpan.FromMinutes(7.7));

        // "Request processing failed" do Instagram: 2 tentativas no máximo, a segunda 20 min depois (antes: até 5 em 15 min).
        var first = RetryPolicy.Decide(ErrorCategory.MediaRejected, 1, 5, null, id, Settings);
        Assert.True(first.Retry);
        Assert.InRange(first.Delay, TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(22));
        Assert.False(RetryPolicy.Decide(ErrorCategory.MediaRejected, 2, 5, null, id, Settings).Retry);
        Assert.Equal(ErrorCategory.MediaRejected, ErrorClassifier.Classify(PublishOutcome.Transient("O Instagram recusou o arquivo do Reel (Request processing failed)")));
    }

    [Fact]
    public async Task Instagram_request_processing_failed_stops_after_two_spaced_attempts()
    {
        using var h = new EngineHarness(Platform.Instagram);
        await h.ImportAsync("Video 1");
        await h.CycleAsync();
        h.Connectors[Platform.Instagram].OnPublish = _ => PublishOutcome.Transient("O Instagram recusou o arquivo do Reel (Request processing failed)");
        h.SetTime(EngineHarness.Local(14, 10));

        await h.CycleAsync();
        var waiting = h.Publication("Video 1", Platform.Instagram);
        Assert.Equal(PublicationState.RetryWait, waiting.State);
        Assert.Equal(EngineHarness.Local(14, 10) + TimeSpan.FromMinutes(20), waiting.NextRetryAtUtc);

        h.SetTime(waiting.NextRetryAtUtc!.Value);
        await h.CycleAsync();
        var failed = h.Publication("Video 1", Platform.Instagram);
        Assert.Equal(PublicationState.Failed, failed.State);
        Assert.Equal(2, h.Connectors[Platform.Instagram].PublishCalls.Count);
        Assert.Equal(nameof(ErrorCategory.MediaRejected), failed.ErrorCategory);
    }

    [Fact]
    public void Uncertain_states_never_go_straight_back_to_uploading()
    {
        foreach (var state in new[] { PublicationState.Unknown, PublicationState.ProviderQueued, PublicationState.ManualRequired, PublicationState.NeedsReconciliation })
        {
            Assert.False(PublicationStateMachine.CanTransition(state, PublicationState.Uploading));
            Assert.False(PublicationStateMachine.CanTransition(state, PublicationState.RetryWait) && state != PublicationState.Unknown);
            Assert.False(PublicationStateMachine.IsTerminal(state));
        }
    }

    [Fact]
    public void Recommendation_needs_enough_finished_sends_and_never_counts_pending_as_success()
    {
        ProviderMetrics M(string provider, int confirmed, int failed, int unknown, int pending) =>
            new(Platform.Instagram, provider, confirmed + failed + unknown + pending, confirmed, failed, unknown, pending,
                confirmed + failed + unknown == 0 ? null : (double)confirmed / (confirmed + failed + unknown), 1, 1, new Dictionary<string, int>(), 0, 0, 0, null);

        Assert.Equal("amostra_insuficiente", PublishingMetrics.Recommend(M("Meta", 24, 4, 0, 0), M("Buffer", 3, 0, 0, 30)).Recommendation);
        Assert.Equal("migrar", PublishingMetrics.Recommend(M("Meta", 24, 5, 0, 0), M("Buffer", 15, 0, 0, 0)).Recommendation);
        Assert.Equal("manter", PublishingMetrics.Recommend(M("Meta", 24, 1, 0, 0), M("Buffer", 10, 1, 1, 0)).Recommendation);
    }
}
