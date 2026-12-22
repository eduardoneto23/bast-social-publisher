using System.Globalization;
using System.Text.Json.Nodes;
using Bast.Application;
using Bast.Application.Publishing;
using Bast.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Bast.Connectors.Buffer;

/// <summary>
/// Entrega o vídeo por um canal do Buffer (TikTok em teste, Instagram experimental). O Bast continua dono da fila, do
/// horário, da legenda e do histórico: no horário do Bast, o post é criado no Buffer para sair em seguida.
/// </summary>
/// <remarks>
/// <para>A API do Buffer não tem upload nem chave de idempotência (documentação oficial). Por isso:</para>
/// <list type="bullet">
/// <item>o vídeo vai por um link público temporário (o mesmo túnel já usado pelo Threads), mantido aberto até o Buffer
/// informar o resultado;</item>
/// <item>antes de pedir o post, grava "buffer-creating:hora". Se a resposta se perder, nada é pedido de novo: a consulta
/// procura o post no canal (mesmo texto, criado depois da hora gravada). Achou = adota o ID. Não achou em duas consultas
/// espaçadas = bloqueia (ou, se o usuário ligar a opção, libera o reenvio);</item>
/// <item>post aceito ("buffer-post:id") nunca é recriado; só consultado até "sent" ou "error".</item>
/// </list>
/// </remarks>
public sealed class BufferConnector(
    Platform platform,
    BufferAuth auth,
    BufferClient client,
    ProviderRouting routing,
    IOptions<BufferOptions> options,
    TimeProvider time,
    IPublicFileShare? files = null,
    IVideoCompactor? compactor = null,
    ICoverFrameFinder? covers = null) : IProviderConnector, ISubmissionTracking
{
    internal const string Creating = "buffer-creating:";
    internal const string Absent = "buffer-absent:";
    internal const string Post = "buffer-post:";
    internal const string Failed = "buffer-failed:";
    internal const string ManualOnly = "buffer-manual";

    private static readonly TimeSpan CreatingGrace = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AbsenceConfirmation = TimeSpan.FromMinutes(5);

    public Platform Platform => platform;
    public string Provider => ProviderNames.Buffer;
    public bool IsSimulation => false;
    public bool IsAvailable => auth.IsConnected && auth.ChannelFor(platform) is not null;

    private DateTime Now => time.GetUtcNow().UtcDateTime;
    private TimeSpan Poll => TimeSpan.FromSeconds(Math.Max(30, options.Value.PollSeconds));

    /// <summary>O Buffer já tem (ou pode ter) o post: o motor só consulta.</summary>
    public bool IsSubmitted(string? externalId) =>
        externalId is not null && (externalId.StartsWith(Post, StringComparison.Ordinal)
                                   || externalId.StartsWith(Creating, StringComparison.Ordinal)
                                   || externalId.StartsWith(Absent, StringComparison.Ordinal));

    /// <summary>Post que o Buffer marcou como erro: nada foi publicado (ver <see cref="ProviderError"/>).</summary>
    public bool EndedWithoutPublishing(string? externalId) =>
        externalId is not null && externalId.StartsWith(Failed, StringComparison.Ordinal);

    public async Task<PublishOutcome> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        // Defesa extra: nunca cria um segundo post para a mesma publicação.
        if (IsSubmitted(request.ExternalId)) return await CheckAsync(request, ct);

        var key = auth.ApiKey;
        var connection = auth.Connection;
        if (key is null || connection?.OrganizationId is null || !auth.IsConnected)
        {
            return PublishOutcome.AuthRequired("O Buffer não está conectado.") with { Category = ErrorCategory.Auth };
        }

        var channel = auth.ChannelFor(platform);
        if (channel is null)
        {
            return PublishOutcome.AuthRequired($"Nenhum canal do {platform} escolhido no Buffer.") with { Category = ErrorCategory.ChannelUnavailable };
        }

        if (channel.Problem is { } problem)
        {
            await auth.AlertChannelAsync(platform, problem, ct);
            return PublishOutcome.AuthRequired($"Buffer: {problem}.") with { Category = ErrorCategory.ChannelUnavailable };
        }

        if (!channel.SupportsAutomatic)
        {
            // Sem publicação automática: não cria lembrete sozinho. O usuário publica e marca no painel.
            return PublishOutcome.Manual(ManualOnly,
                $"O canal do {platform} no Buffer só aceita lembrete (sem publicação automática). Publique pelo app e marque no painel.", TimeSpan.FromMinutes(30));
        }

        if (files is null) return PublishOutcome.Permanent("Sem como disponibilizar o vídeo ao Buffer (link temporário indisponível).");
        var videoPath = await UploadPathAsync(request.VideoPath, ct);
        var share = await files.ShareAsync(request.PublicationId, videoPath, ct);
        if (share.Url is null)
        {
            return share.Missing
                ? PublishOutcome.Permanent($"Não foi possível abrir o link do vídeo para o Buffer: {share.Problem}")
                : PublishOutcome.Offline($"Não foi possível abrir o link do vídeo para o Buffer: {share.Problem}");
        }

        var cover = await CoverOffsetAsync(request, ct);

        // Gravado ANTES do pedido: se a resposta se perder, a consulta procura o post em vez de criar outro.
        var startedAt = Now;
        await request.SaveExternalIdAsync(Creating + Ms(startedAt));

        var response = await client.SendAsync(key, BufferClient.CreatePostMutation, new { input = BuildInput(channel, request.Text, share.Url, cover, startedAt) }, ct);
        string? warning = null;
        if (cover is not null && CoverRefusal(response) is { } refusal)
        {
            // Recusa tipada por causa do quadro da capa: o post não foi criado. Vai de novo, uma vez, sem a capa.
            warning = $"A capa não foi aplicada no {platform} pelo Buffer ({refusal}). O vídeo saiu com a capa automática.";
            response = await client.SendAsync(key, BufferClient.CreatePostMutation, new { input = BuildInput(channel, request.Text, share.Url, null, startedAt) }, ct);
        }

        var outcome = await CreateResultAsync(request, response, ct);
        return warning is null ? outcome : outcome with { Warning = warning };
    }

    private async Task<PublishOutcome> CreateResultAsync(PublishRequest request, BufferResponse response, CancellationToken ct)
    {
        if (response.Ok)
        {
            var payload = response.Data?["createPost"];
            var typename = payload?["__typename"]?.GetValue<string>();
            if (typename == "PostActionSuccess" && payload?["post"]?["id"]?.GetValue<string>() is { } postId)
            {
                await request.SaveExternalIdAsync(Post + postId);
                return await InterpretAndCloseAsync(payload["post"]!, postId, request);
            }

            var message = payload?["message"]?.GetValue<string>() ?? "Resposta do Buffer sem o post criado.";
            switch (typename)
            {
                // Erros tipados de validação: o post não foi criado (documentação: "the post is not created").
                case "InvalidInputError" when IsUnreadableUrl(message):
                    // O Buffer não conseguiu baixar o vídeo pelo link (visto com túnel recém-aberto). O post não foi criado,
                    // então tentar de novo é seguro; o link continua aberto e já estará acessível na próxima tentativa.
                    return await NotCreatedAsync(request, PublishOutcome.Transient(
                        $"O Buffer não conseguiu ler o vídeo pelo link temporário ({message}). Nada foi criado; nova tentativa em seguida.") with { Category = ErrorCategory.Transient });
                case "InvalidInputError":
                    return await NotCreatedAsync(request, PublishOutcome.Permanent($"O Buffer recusou o post: {message}") with { Category = ErrorCategory.InvalidContent });
                case "LimitReachedError":
                    return await NotCreatedAsync(request, PublishOutcome.Permanent($"Limite do plano do Buffer atingido: {message}") with { Category = ErrorCategory.Permission });
                case "UnauthorizedError":
                    await auth.MarkNeedsReauthAsync(message, ct);
                    return await NotCreatedAsync(request, PublishOutcome.AuthRequired($"O Buffer recusou a chave: {message}") with { Category = ErrorCategory.Auth });
                case "NotFoundError":
                    await auth.AlertChannelAsync(platform, message, ct);
                    return await NotCreatedAsync(request, PublishOutcome.AuthRequired($"O Buffer não encontrou o canal: {message}") with { Category = ErrorCategory.ChannelUnavailable });
                default:
                    // UnexpectedError (ou tipo novo): não dá para afirmar que o post não existe. Reconciliar.
                    return PublishOutcome.Unknown($"O Buffer respondeu com erro inesperado ao criar o post ({message}). O sistema vai procurar o post antes de qualquer coisa.");
            }
        }

        switch (response.Result)
        {
            // Recusado antes de executar: comprovadamente nada foi criado.
            case BufferResult.Unauthorized:
                await auth.MarkNeedsReauthAsync(BufferAuth.Describe(response), ct);
                return await NotCreatedAsync(request, PublishOutcome.AuthRequired(BufferAuth.Describe(response)) with { Category = ErrorCategory.Auth });
            case BufferResult.Forbidden:
                return await NotCreatedAsync(request, PublishOutcome.Permanent(BufferAuth.Describe(response)) with { Category = ErrorCategory.Permission });
            case BufferResult.RateLimited:
                return await NotCreatedAsync(request, PublishOutcome.RateLimited(BufferAuth.Describe(response), response.RetryAfter));
            case BufferResult.Rejected:
                return await NotCreatedAsync(request, PublishOutcome.Permanent($"O Buffer recusou o pedido: {response.Message}") with { Category = ErrorCategory.InvalidContent });
            case BufferResult.NotSent:
                return await NotCreatedAsync(request, PublishOutcome.Offline(BufferAuth.Describe(response)));
            default:
                // Timeout, queda, 5xx, UNEXPECTED: o post PODE existir. Nunca recriar sem procurar antes.
                return PublishOutcome.Unknown($"Sem confirmação do Buffer ao criar o post ({response.Message}). O sistema vai procurar o post antes de qualquer coisa.");
        }
    }

    public async Task<PublishOutcome> CheckAsync(PublishRequest request, CancellationToken ct)
    {
        var externalId = request.ExternalId;
        if (externalId == ManualOnly)
        {
            return PublishOutcome.Manual(ManualOnly, "Aguardando você publicar manualmente e marcar no painel.", TimeSpan.FromMinutes(30));
        }

        if (string.IsNullOrEmpty(externalId) || externalId.StartsWith(Failed, StringComparison.Ordinal))
        {
            return PublishOutcome.NotFound("Nada foi aceito pelo Buffer para esta publicação.");
        }

        var key = auth.ApiKey;
        var connection = auth.Connection;
        if (key is null || connection?.OrganizationId is null)
        {
            return PublishOutcome.Unknown("O Buffer não está conectado; não foi possível consultar o post.") with { Category = ErrorCategory.Monitoring };
        }

        if (externalId.StartsWith(Post, StringComparison.Ordinal))
        {
            var postId = externalId[Post.Length..];
            var response = await client.SendAsync(key, BufferClient.PostQuery, new { input = new { id = postId } }, ct);
            if (response.Ok && response.Data?["post"] is { } post) return await InterpretAndCloseAsync(post, postId, request);
            return await CheckFailedAsync(response, ct, postGone: response.Result == BufferResult.NotFound);
        }

        return await ReconcileAsync(key, connection.OrganizationId, request, externalId, ct);
    }

    /// <summary>Resposta do pedido de criação perdida: procura o post no canal antes de qualquer outra coisa.</summary>
    private async Task<PublishOutcome> ReconcileAsync(string key, string organizationId, PublishRequest request, string externalId, CancellationToken ct)
    {
        var parts = externalId[(externalId.IndexOf(':') + 1)..].Split(':');
        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var createdMs))
        {
            return PublishOutcome.Blocked("Registro do envio ao Buffer ilegível; reenvio bloqueado por segurança.");
        }

        var createdAt = DateTimeOffset.FromUnixTimeMilliseconds(createdMs).UtcDateTime;
        var channel = auth.ChannelFor(platform);
        if (channel is null) return PublishOutcome.Unknown("Canal do Buffer não escolhido; não foi possível procurar o post.") with { Category = ErrorCategory.Monitoring };

        var response = await client.SendAsync(key, BufferClient.FindPostsQuery, new
        {
            input = new
            {
                organizationId,
                filter = new { channelIds = new[] { channel.Id }, createdAt = new { start = Iso(createdAt - TimeSpan.FromMinutes(10)) } },
                sort = new[] { new { field = "createdAt", direction = "desc" } },
            },
        }, ct);
        if (!response.Ok) return await CheckFailedAsync(response, ct, postGone: false);

        var wanted = Normalize(request.Text);
        var match = (response.Data?["posts"]?["edges"] as JsonArray ?? [])
            .Select(e => e?["node"])
            .FirstOrDefault(n => n?["id"] is not null && Normalize(n["text"]?.GetValue<string>()) == wanted);
        if (match is not null)
        {
            var postId = match["id"]!.GetValue<string>();
            await request.SaveExternalIdAsync(Post + postId);
            return await InterpretAndCloseAsync(match, postId, request);
        }

        var now = Now;
        if (externalId.StartsWith(Creating, StringComparison.Ordinal))
        {
            if (now - createdAt < CreatingGrace)
            {
                return PublishOutcome.Unknown("Procurando o post no Buffer (pode ainda estar sendo criado).") with { RetryAfter = TimeSpan.FromMinutes(1) };
            }

            await request.SaveExternalIdAsync($"{Absent}{createdMs}:{Ms(now)}");
            return PublishOutcome.Unknown("O post não apareceu no Buffer; nova verificação em 5 min antes de decidir.") with { RetryAfter = AbsenceConfirmation };
        }

        var firstEmpty = parts.Length > 1 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
            : now;
        if (now - firstEmpty < AbsenceConfirmation)
        {
            return PublishOutcome.Unknown("Aguardando a segunda verificação no Buffer.") with { RetryAfter = AbsenceConfirmation - (now - firstEmpty) };
        }

        // Duas consultas espaçadas confirmaram: o Buffer não tem o post.
        await StopShareAsync(request);
        if (routing.Settings.BufferAutoResendAfterVerifiedAbsence)
        {
            await request.SaveExternalIdAsync("");
            return PublishOutcome.NotFound("Duas consultas espaçadas confirmaram que o Buffer não criou o post; reenvio liberado.");
        }

        return PublishOutcome.Blocked(
            "A resposta do Buffer se perdeu e o post não aparece no canal em duas consultas espaçadas. " +
            "Reenvio bloqueado: confira o Buffer e a rede e resolva no painel.");
    }

    private async Task<PublishOutcome> CheckFailedAsync(BufferResponse response, CancellationToken ct, bool postGone)
    {
        if (postGone)
        {
            return PublishOutcome.Blocked("O post não existe mais no Buffer (apagado lá?). Pode ter sido publicado: confira a rede e resolva no painel.");
        }

        if (response.Result == BufferResult.Unauthorized) await auth.MarkNeedsReauthAsync(BufferAuth.Describe(response), ct);
        var outcome = PublishOutcome.Unknown($"Não foi possível consultar o Buffer: {BufferAuth.Describe(response)}") with { Category = ErrorCategory.Monitoring };
        return response.Result == BufferResult.RateLimited && response.RetryAfter is { } wait ? outcome with { RetryAfter = wait } : outcome;
    }

    private async Task<PublishOutcome> InterpretAndCloseAsync(JsonNode post, string postId, PublishRequest request)
    {
        var outcome = Interpret(post, postId, request);
        if (outcome.Kind is PublishOutcomeKind.Published or PublishOutcomeKind.Permanent) await StopShareAsync(request);
        if (outcome.Kind == PublishOutcomeKind.Permanent) await request.SaveExternalIdAsync(Failed + postId);
        return outcome;
    }

    /// <summary>Situação de um post do Buffer (status: draft, error, needs_approval, scheduled, sending, sent).</summary>
    private PublishOutcome Interpret(JsonNode post, string postId, PublishRequest request)
    {
        var status = post["status"]?.GetValue<string>();
        var scheduling = post["schedulingType"]?.GetValue<string>();
        var notification = post["notificationStatus"]?.GetValue<string>();
        var link = post["externalLink"]?.GetValue<string>();
        var id = Post + postId;

        if (status == "sent" || notification == "markedAsPublished") return PublishOutcome.Published(id, link);
        return status switch
        {
            "error" => ProviderError(post["error"]?["message"]?.GetValue<string>(), status),
            "needs_approval" => PublishOutcome.Manual(id, "O post está aguardando aprovação no Buffer.", Poll, status),
            "draft" => PublishOutcome.Manual(id, "O post ficou como rascunho no Buffer.", Poll, status),
            _ when scheduling == "notification" => PublishOutcome.Manual(id,
                "O Buffer vai lembrar no celular para publicar à mão (canal sem publicação automática).", Poll, status),
            "scheduled" or "sending" => PublishOutcome.Queued(id, status, Poll),
            _ => PublishOutcome.Queued(id, status, Poll),
        };
    }

    /// <summary>
    /// Post que o Buffer marcou como <c>error</c>: nada foi publicado. Continua sendo falha definitiva (o post com erro
    /// ainda existe no Buffer; criar outro sozinho seria um segundo post), mas a categoria segue a mensagem: o Buffer
    /// costuma responder com um texto genérico ("An unknown error has occurred. Please retry"), que não é conteúdo inválido.
    /// </summary>
    public static PublishOutcome ProviderError(string? message, string? status)
    {
        var reason = string.IsNullOrWhiteSpace(message) ? "motivo não informado" : message.Trim().TrimEnd('.');
        var category = ClassifyProviderError(message);
        var hint = category switch
        {
            ErrorCategory.MediaRejected => " O Buffer ou a rede não aceitou o arquivo do vídeo.",
            ErrorCategory.InvalidContent => "",
            _ => " Erro genérico do Buffer (não aponta problema no vídeo nem na legenda).",
        };
        return new PublishOutcome(PublishOutcomeKind.Permanent, Error: $"O Buffer não conseguiu publicar: {reason}.{hint} Nada foi publicado.",
            Category: category, ProviderStatus: status);
    }

    /// <summary>Recusa por não conseguir buscar a mídia pelo endereço (ex.: "Video could not be read from its URL").</summary>
    public static bool IsUnreadableUrl(string? message) =>
        message is not null && message.Contains("could not be read", StringComparison.OrdinalIgnoreCase)
                            && message.Contains("URL", StringComparison.OrdinalIgnoreCase);

    /// <summary>Categoria pela mensagem do Buffer: legenda/política = conteúdo; arquivo/formato = mídia; o resto é falha do provedor.</summary>
    public static ErrorCategory ClassifyProviderError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return ErrorCategory.Transient;
        var m = message.ToLowerInvariant();
        string[] content = ["caption", "too long", "character", "hashtag", "mention", "violat", "policy", "not allowed"];
        string[] media = ["video", "media", "file", "download", "fetch", "url", "format", "codec", "resolution", "aspect", "duration", "too large", "size"];
        if (content.Any(m.Contains)) return ErrorCategory.InvalidContent;
        if (media.Any(m.Contains)) return ErrorCategory.MediaRejected;
        return ErrorCategory.Transient;
    }

    /// <summary>
    /// Capa pelo Buffer: a API não aceita imagem (recusa <c>video.thumbnailUrl</c>), só um quadro do próprio vídeo
    /// (<c>video.metadata.thumbnailOffset</c>, em ms). Usa o quadro mais parecido com a referência/thumbnail da pasta.
    /// Qualquer problema aqui = capa automática; o envio do vídeo nunca depende disso.
    /// </summary>
    private async Task<int?> CoverOffsetAsync(PublishRequest request, CancellationToken ct)
    {
        if (covers is null || !options.Value.UseCoverFrame) return null;
        try
        {
            var image = CoverFrame.ImageFor(request.VideoPath, request.ThumbnailPath);
            if (image is null) return null;
            var offset = await covers.FindAsync(request.VideoPath, image, ct);
            return offset is { } o && o >= TimeSpan.Zero ? (int)o.TotalMilliseconds : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Motivo, quando o Buffer recusou o pedido (sem criar o post) por causa do quadro da capa.</summary>
    internal static string? CoverRefusal(BufferResponse response)
    {
        string? message = null;
        if (response.Ok && response.Data?["createPost"] is { } payload && payload["__typename"]?.GetValue<string>() == "InvalidInputError")
        {
            message = payload["message"]?.GetValue<string>();
        }
        else if (response.Result == BufferResult.Rejected)
        {
            message = response.Message;
        }

        return message is not null && (message.Contains("thumbnail", StringComparison.OrdinalIgnoreCase)
                                       || message.Contains("offset", StringComparison.OrdinalIgnoreCase)
                                       || message.Contains("cover", StringComparison.OrdinalIgnoreCase))
            ? message.Trim().TrimEnd('.')
            : null;
    }

    private object BuildInput(BufferChannel channel, string text, string videoUrl, int? coverOffsetMs, DateTime now)
    {
        var dueAt = Iso(now + TimeSpan.FromSeconds(Math.Max(30, options.Value.DueDelaySeconds)));
        object video = coverOffsetMs is { } ms
            ? new { url = videoUrl, metadata = new { thumbnailOffset = ms } }
            : new { url = videoUrl };
        var assets = new[] { new { video } };
        if (platform == Platform.Instagram)
        {
            return new
            {
                channelId = channel.Id, text, schedulingType = "automatic", mode = "customScheduled", dueAt, assets,
                metadata = new { instagram = new { type = "reel", shouldShareToFeed = options.Value.InstagramShareToFeed } },
                source = "bast-social-publisher",
            };
        }

        return new { channelId = channel.Id, text, schedulingType = "automatic", mode = "customScheduled", dueAt, assets, source = "bast-social-publisher" };
    }

    private async Task<PublishOutcome> NotCreatedAsync(PublishRequest request, PublishOutcome outcome)
    {
        // Comprovado que o post não foi criado: limpa a marca (o próximo envio é seguro). O link fecha, menos quando
        // vai haver nova tentativa: aí o mesmo endereço, já acessível, é reaproveitado (e fecha no prazo de 30 min).
        await request.SaveExternalIdAsync("");
        if (outcome.Kind != PublishOutcomeKind.Transient) await StopShareAsync(request);
        return outcome;
    }

    private Task StopShareAsync(PublishRequest request) => files?.StopAsync(request.PublicationId) ?? Task.CompletedTask;

    private async Task<string> UploadPathAsync(string videoPath, CancellationToken ct)
    {
        if (compactor is null || !ShouldCompact(platform, new FileInfo(videoPath).Length, options.Value)) return videoPath;
        return await compactor.CompactAsync(videoPath, ct) ?? videoPath;
    }

    /// <summary>Vai a cópia leve quando o arquivo passa do limite da rede (0 = nunca).</summary>
    public static bool ShouldCompact(Platform platform, long bytes, BufferOptions options)
    {
        var limit = platform switch
        {
            Platform.Instagram => options.InstagramCompactAboveMb,
            Platform.TikTok => options.TikTokCompactAboveMb,
            _ => 0,
        };
        return limit > 0 && bytes > limit * 1048576L;
    }

    internal static string Normalize(string? text) => (text ?? "").Replace("\r\n", "\n").Trim();

    private static string Ms(DateTime utc) => new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    private static string Iso(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

public static class BufferServiceCollectionExtensions
{
    /// <summary>Buffer para TikTok e Instagram. Só entra em uso se o roteamento escolher o Buffer para a rede.</summary>
    public static IServiceCollection AddBufferConnector(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<BufferOptions>(configuration.GetSection(BufferOptions.SectionName));
        // Sem log de pedidos HTTP: o cabeçalho de autorização nunca chega aos logs. O prazo é controlado por pedido.
        services.AddHttpClient(BufferClient.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan).RemoveAllLoggers();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<BufferClient>();
        services.AddSingleton<BufferAuth>();
        foreach (var platform in new[] { Platform.TikTok, Platform.Instagram })
        {
            services.AddSingleton<IPlatformConnector>(sp => new BufferConnector(platform, sp.GetRequiredService<BufferAuth>(),
                sp.GetRequiredService<BufferClient>(), sp.GetRequiredService<ProviderRouting>(), sp.GetRequiredService<IOptions<BufferOptions>>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetService<IPublicFileShare>(), sp.GetService<IVideoCompactor>(),
                sp.GetService<ICoverFrameFinder>()));
        }

        return services;
    }
}
