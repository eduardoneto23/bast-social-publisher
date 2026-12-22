using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Bast.Application.Publishing;
using Bast.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Bast.Connectors.Meta;

public sealed class InstagramOptions
{
    public const string SectionName = "Instagram";

    /// <summary>Quando verdadeiro, o Reel também aparece no feed do perfil.</summary>
    public bool ShareToFeed { get; set; } = true;

    /// <summary>
    /// Envia a thumbnail como capa do Reel por um link temporário (túnel público). Desligado por padrão:
    /// o Instagram muitas vezes não consegue buscar a imagem pelo túnel e recusa o Reel inteiro.
    /// </summary>
    public bool UseCover { get; set; }

    /// <summary>
    /// Sem a capa por link (<see cref="UseCover"/>), escolhe a capa entre os quadros do próprio vídeo (thumb_offset, em ms):
    /// o quadro mais parecido com a "referencia.png" da pasta (ou, sem ela, com a thumbnail). Sem um quadro parecido de
    /// verdade, vai a capa automática do Instagram.
    /// </summary>
    public bool UseCoverFrame { get; set; } = true;

    /// <summary>
    /// Acima deste tamanho (MB) vai uma cópia mais leve do vídeo: o servidor de upload da Meta recusa
    /// arquivos grandes ("Request processing failed"). 0 desliga.
    /// </summary>
    public int CompactAboveMb { get; set; } = 90;
}

/// <summary>
/// Reels no Instagram, pela API de publicação de conteúdo com upload direto do arquivo:
/// criar o contêiner, enviar o vídeo, aguardar o processamento e publicar.
///
/// Nada fica visível no Instagram antes do pedido de publicação (media_publish), então todas as
/// etapas anteriores podem ser refeitas. Esse pedido é feito uma única vez por contêiner: o estado
/// "container-publishing" é gravado antes dele e, se a resposta se perder, o sistema só consulta o
/// contêiner até a Meta informar PUBLISHED, sem pedir de novo.
/// </summary>
/// <remarks>
/// Capa (só com Instagram:UseCover ligado): se a pasta tem a imagem da thumbnail, ela vai como capa do Reel (cover_url). A API só aceita a capa
/// por link público, então o sistema abre um link temporário para a imagem (<see cref="IPublicFileShare"/>)
/// enquanto o Instagram processa o vídeo. Sem o link, o Reel sai com a capa automática. Se o Instagram não
/// conseguir processar o Reel com a capa, o envio é refeito uma vez sem ela.
/// Sem a capa por link (o padrão), a capa é um quadro do próprio vídeo (thumb_offset): o mais parecido com a
/// "referencia.png" da pasta ou com a thumbnail (<see cref="InstagramOptions.UseCoverFrame"/>).
/// </remarks>
public sealed class InstagramConnector(IHttpClientFactory httpFactory, MetaAuth auth, IOptions<InstagramOptions> options,
    IPublicFileShare? files = null, IVideoCompactor? compactor = null, ICoverFrameFinder? covers = null)
    : MetaConnectorBase(httpFactory, auth), IPlatformConnector
{
    internal const string Uploading = "container-uploading";
    internal const string Ready = "container";
    internal const string Publishing = "container-publishing";

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);
    /// <summary>Depois do aviso de erro no upload, quanto tempo o contêiner pode ficar em processamento.</summary>
    private static readonly TimeSpan UploadErrorPatience = TimeSpan.FromMinutes(30);
    /// <summary>Quantas vezes o envio do arquivo é retomado do ponto onde parou, no mesmo contêiner.</summary>
    internal const int MaxResumes = 6;

    /// <summary>Publicações cujo upload respondeu erro: quando e qual, para decidir pelo estado do contêiner.</summary>
    private readonly ConcurrentDictionary<Guid, (DateTime At, string Message)> _uploadErrors = new();

    /// <summary>Arquivo e endereço do envio em andamento (para retomar do byte onde a Meta parou).</summary>
    private readonly ConcurrentDictionary<Guid, UploadInfo> _uploads = new();

    /// <summary>Publicações em que o arquivo não passou: o próximo contêiner leva a cópia leve, qualquer que seja o tamanho.</summary>
    private readonly ConcurrentDictionary<Guid, bool> _forceLight = new();

    private sealed record UploadInfo(string Path, string Url, bool Light)
    {
        public int Resumes { get; set; }
    }

    /// <summary>Estado do envio do arquivo segundo o contêiner (video_status.uploading_phase).</summary>
    private sealed record UploadState(string? StatusCode, string? Status, bool Complete, long? Bytes);

    /// <summary>Publicações cujo contêiner foi criado com capa (para refazer sem ela se o Instagram recusar).</summary>
    private readonly ConcurrentDictionary<Guid, bool> _withCover = new();

    /// <summary>Publicações que já falharam com a capa: o próximo envio vai sem ela.</summary>
    private readonly ConcurrentDictionary<Guid, bool> _withoutCover = new();

    public Platform Platform => Platform.Instagram;
    public bool IsSimulation => false;
    public bool IsAvailable => Auth.Connection?.InstagramUserId is not null;

    public async Task<PublishOutcome> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        var connection = Auth.Connection;
        if (connection?.InstagramUserId is null) return PublishOutcome.AuthRequired("A conta do Instagram não está conectada.");

        try
        {
            var (stage, containerId) = Graph.Split(request.ExternalId);
            if (stage is Ready or Publishing) return await CheckContainerAsync(connection, request, stage, containerId, ct);
            if (stage == "" && containerId != "") return PublishOutcome.Published(containerId, null); // já publicado

            // Novo envio, ou upload anterior interrompido: um contêiner não publicado é descartável.
            // Arquivo grande: a cópia leve é feita antes de criar o contêiner (ele expira se demorar).
            var light = _forceLight.ContainsKey(request.PublicationId) && compactor is not null;
            var videoPath = light ? await compactor!.CompactAsync(request.VideoPath, ct) ?? request.VideoPath : await UploadPathAsync(request.VideoPath, ct);
            var fields = new List<(string Key, string Value)>
            {
                ("media_type", "REELS"), ("upload_type", "resumable"), ("caption", request.Text),
                ("share_to_feed", options.Value.ShareToFeed ? "true" : "false"),
            };
            var cover = await ShareCoverAsync(request, ct);
            if (cover is not null) fields.Add(("cover_url", cover));
            else if (await CoverOffsetAsync(request, ct) is { } offsetMs) fields.Add(("thumb_offset", offsetMs.ToString(CultureInfo.InvariantCulture)));

            var create = await SendAsync(HttpMethod.Post, $"{Graph.Api}/{connection.InstagramUserId}/media", connection.PageToken,
                Form([.. fields]), ct);
            if (create.Error is not null)
            {
                await StopCoverAsync(request);
                return await FailAsync(create.Error, create.Status, "O Instagram não criou o Reel", ct);
            }

            containerId = Graph.Text(create.Body, "id") ?? throw new JsonException("Resposta do Instagram sem id do contêiner.");
            var uploadUrl = Graph.Text(create.Body, "uri") ?? $"{Graph.Upload}/ig-api-upload/{Graph.Version}/{containerId}";
            await request.SaveExternalIdAsync($"{Uploading}:{containerId}");
            _uploadErrors.TryRemove(request.PublicationId, out _);
            var info = _uploads[request.PublicationId] = new UploadInfo(videoPath, uploadUrl, light);
            return await UploadAsync(connection, request, containerId, info, 0, ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // O arquivo sumiu no meio do envio (pasta movida de AGENDADOS para PUBLICANDO): não é queda de rede.
            return await DiscardContainerAsync(request, $"O arquivo do vídeo mudou de lugar durante o envio ({ex.Message}).");
        }
        catch (Exception ex) when (Graph.IsConnectivity(ex, ct))
        {
            return PublishOutcome.Offline($"Sem conexão com o Instagram ({ex.Message}). O envio será refeito.");
        }
    }

    /// <summary>
    /// Contêiner que não tem como terminar (o arquivo não chegou e não há como retomar): é descartado e o envio
    /// recomeça do zero, com o caminho atual do vídeo. Nada foi publicado, então não há risco de post duplicado.
    /// </summary>
    private async Task<PublishOutcome> DiscardContainerAsync(PublishRequest request, string reason)
    {
        _uploads.TryRemove(request.PublicationId, out _);
        _uploadErrors.TryRemove(request.PublicationId, out _);
        await StopCoverAsync(request);
        await request.SaveExternalIdAsync("");
        return PublishOutcome.Transient($"{reason} Nada foi publicado; o envio será refeito do início.");
    }

    public async Task<PublishOutcome> CheckAsync(PublishRequest request, CancellationToken ct)
    {
        var connection = Auth.Connection;
        if (connection?.InstagramUserId is null) return PublishOutcome.Unknown("A conta do Instagram não está conectada.");

        var (stage, containerId) = Graph.Split(request.ExternalId);
        if (stage is not (Ready or Publishing))
        {
            return PublishOutcome.NotFound("O envio do Reel não foi concluído; será refeito.");
        }

        try
        {
            return await CheckContainerAsync(connection, request, stage, containerId, ct);
        }
        catch (Exception ex) when (stage == Ready && ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return await DiscardContainerAsync(request, $"O arquivo do vídeo mudou de lugar durante o envio ({ex.Message}).");
        }
        catch (Exception ex) when (Graph.IsConnectivity(ex, ct))
        {
            // Se a queda foi durante o pedido de publicação, o estado "container-publishing" já está gravado.
            return PublishOutcome.Unknown($"Sem conexão com o Instagram ({ex.Message}).");
        }
    }

    private async Task<PublishOutcome> CheckContainerAsync(MetaConnection connection, PublishRequest request, string stage, string containerId, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Get, $"{Graph.Api}/{containerId}?fields=status_code,status,video_status", connection.PageToken, null, ct);
        if (response.Error is not null)
        {
            if (response.Error.IsAuth || response.Error.IsPermission) await Auth.MarkNeedsReauthAsync(response.Error.Message, ct);
            return PublishOutcome.Unknown($"Não foi possível consultar o Reel no Instagram: {response.Error.Message}");
        }

        var state = ReadState(response.Body);
        var statusCode = state.StatusCode;
        // Fora de IN_PROGRESS o Instagram já buscou a capa: o link temporário pode fechar.
        if (statusCode != "IN_PROGRESS") await StopCoverAsync(request);

        var uploadError = _uploadErrors.TryGetValue(request.PublicationId, out var noted) ? noted : default((DateTime At, string Message)?);
        if (statusCode != "IN_PROGRESS") _uploadErrors.TryRemove(request.PublicationId, out _);

        if (statusCode == "IN_PROGRESS" && stage == Ready && !state.Complete)
        {
            if (!_uploads.TryGetValue(request.PublicationId, out var current))
            {
                // Upload incompleto sem o registro do envio (serviço reiniciado): o contêiner nunca terminaria
                // sozinho, só expiraria em ~24 h. Recomeça agora.
                return await DiscardContainerAsync(request, "O envio do arquivo do Reel foi interrompido e não há como retomá-lo.");
            }

            if (!File.Exists(current.Path))
            {
                // A pasta do vídeo mudou de lugar (AGENDADOS -> PUBLICANDO) depois que o envio começou.
                if (current.Light || !File.Exists(request.VideoPath))
                {
                    return await DiscardContainerAsync(request, $"O arquivo do envio não existe mais ({current.Path}).");
                }

                _uploads[request.PublicationId] = current with { Path = request.VideoPath };
            }
        }

        if (uploadError is { } error && statusCode == "IN_PROGRESS" && stage == Ready
            && _uploads.TryGetValue(request.PublicationId, out var info) && !state.Complete && state.Bytes is { } received
            && received < new FileInfo(info.Path).Length && info.Resumes < MaxResumes)
        {
            // O arquivo não chegou inteiro: retoma do byte onde a Meta parou, no mesmo contêiner.
            return await UploadAsync(connection, request, containerId, info, received, ct);
        }

        if (uploadError is { } stalled && statusCode == "IN_PROGRESS" && DateTime.UtcNow - stalled.At > UploadErrorPatience)
        {
            // Upload com erro e o contêiner parado: o arquivo não chegou.
            _uploadErrors.TryRemove(request.PublicationId, out _);
            return await RetryLighterOrFailAsync(request,
                $"O Instagram recusou o arquivo do Reel ({stalled.Message}) e não terminou de processar em {UploadErrorPatience.TotalMinutes:0} min.");
        }

        if (uploadError is { } failedUpload && statusCode is "ERROR" or "EXPIRED")
        {
            return await RetryLighterOrFailAsync(request,
                $"O Instagram recusou o arquivo do Reel ({failedUpload.Message}); contêiner {statusCode}: {state.Status ?? "motivo não informado"}.");
        }

        switch (statusCode)
        {
            case "PUBLISHED":
                return PublishOutcome.Published(containerId, null);

            case "ERROR" when _withCover.TryRemove(request.PublicationId, out _):
                // Pode ter sido a capa: o próximo envio vai sem ela.
                _withoutCover[request.PublicationId] = true;
                await request.SaveExternalIdAsync("");
                return PublishOutcome.Transient(
                    $"O Instagram não processou o Reel com a capa ({Graph.Text(response.Body, "status") ?? "motivo não informado"}); o envio será refeito sem a capa.");

            case "ERROR":
                return PublishOutcome.Permanent($"O Instagram não conseguiu processar o vídeo: {Graph.Text(response.Body, "status") ?? "motivo não informado"}.");

            case "EXPIRED":
                await request.SaveExternalIdAsync("");
                return PublishOutcome.NotFound("O contêiner expirou no Instagram sem ser publicado; o envio será refeito.");

            case "IN_PROGRESS":
                return PublishOutcome.Processing($"{stage}:{containerId}", PollInterval);

            case "FINISHED" when stage == Publishing:
                // A publicação já foi pedida e a resposta se perdeu. Pedir de novo poderia duplicar o post.
                return PublishOutcome.Unknown("A publicação foi pedida ao Instagram, mas ainda não foi confirmada. Confira o perfil; o sistema continua consultando.");

            case "FINISHED":
                return await PublishContainerAsync(connection, request, containerId, ct);

            default:
                return PublishOutcome.Unknown("O Instagram informou um estado desconhecido para o Reel.");
        }
    }

    private async Task<PublishOutcome> PublishContainerAsync(MetaConnection connection, PublishRequest request, string containerId, CancellationToken ct)
    {
        await request.SaveExternalIdAsync($"{Publishing}:{containerId}");

        var publish = await SendAsync(HttpMethod.Post, $"{Graph.Api}/{connection.InstagramUserId}/media_publish", connection.PageToken,
            Form(("creation_id", containerId)), ct);
        if (publish.Error is not null)
        {
            // A Meta respondeu com erro: a publicação não aconteceu, então o pedido pode ser repetido depois.
            await request.SaveExternalIdAsync($"{Ready}:{containerId}");
            return await FailAsync(publish.Error, publish.Status, "O Instagram não publicou o Reel", ct);
        }

        var mediaId = Graph.Text(publish.Body, "id") ?? containerId;
        await request.SaveExternalIdAsync(mediaId);
        _uploads.TryRemove(request.PublicationId, out _);
        _forceLight.TryRemove(request.PublicationId, out _);

        string? permalink = null;
        try
        {
            var media = await SendAsync(HttpMethod.Get, $"{Graph.Api}/{mediaId}?fields=permalink", connection.PageToken, null, ct);
            if (media.Error is null) permalink = Graph.Text(media.Body, "permalink");
        }
        catch (Exception ex) when (Graph.IsConnectivity(ex, ct))
        {
            // O Reel já está publicado; só o link ficou sem ser lido.
        }

        return PublishOutcome.Published(mediaId, permalink);
    }

    /// <summary>
    /// Envia o arquivo a partir de <paramref name="offset"/>. Se o servidor de upload cortar o envio ("Request processing
    /// failed"), pergunta ao contêiner quantos bytes chegaram (video_status.uploading_phase.bytes_transferred) e continua
    /// dali, no mesmo contêiner, até <see cref="MaxResumes"/> vezes. Quem decide se deu certo é sempre o contêiner.
    /// </summary>
    private async Task<PublishOutcome> UploadAsync(MetaConnection connection, PublishRequest request, string containerId,
        UploadInfo info, long offset, CancellationToken ct)
    {
        var size = new FileInfo(info.Path).Length;
        Graph.Error? last = null;
        while (true)
        {
            var upload = await SendBytesAsync(connection, info, offset, size, ct);
            if (upload.Error is null)
            {
                last = null;
                break;
            }

            last = upload.Error;
            if (last.IsAuth || last.IsPermission || last.IsRateLimit)
            {
                await StopCoverAsync(request);
                return await FailAsync(last, upload.Status, "O Instagram recusou o arquivo do Reel", ct);
            }

            if (info.Resumes >= MaxResumes) break;
            var state = await ReadStateAsync(connection, containerId, ct);
            if (state.Complete || state.Bytes is not { } received || received >= size || received <= offset && offset > 0) break;

            info.Resumes++;
            offset = received;
        }

        if (last is not null) _uploadErrors[request.PublicationId] = (DateTime.UtcNow, last.Message);
        await request.SaveExternalIdAsync($"{Ready}:{containerId}");
        return PublishOutcome.Processing($"{Ready}:{containerId}", PollInterval);
    }

    private async Task<(Graph.Error? Error, int Status)> SendBytesAsync(MetaConnection connection, UploadInfo info, long offset, long size, CancellationToken ct)
    {
        await using var file = new FileStream(info.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
        file.Seek(offset, SeekOrigin.Begin);
        var content = new StreamContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = size - offset;
        content.Headers.Add("offset", offset.ToString(CultureInfo.InvariantCulture));
        content.Headers.Add("file_size", size.ToString(CultureInfo.InvariantCulture));
        var upload = await SendAsync(HttpMethod.Post, info.Url, connection.PageToken, content, ct, scheme: "OAuth");
        return (upload.Error, upload.Status);
    }

    private async Task<UploadState> ReadStateAsync(MetaConnection connection, string containerId, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Get, $"{Graph.Api}/{containerId}?fields=status_code,status,video_status", connection.PageToken, null, ct);
        return response.Error is null ? ReadState(response.Body) : new UploadState(null, null, false, null);
    }

    private static UploadState ReadState(JsonElement body)
    {
        bool complete = false;
        long? bytes = null;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("video_status", out var video) && video.ValueKind == JsonValueKind.Object
            && video.TryGetProperty("uploading_phase", out var phase) && phase.ValueKind == JsonValueKind.Object)
        {
            complete = Graph.Text(phase, "status") == "complete";
            foreach (var name in new[] { "bytes_transferred", "bytes_transfered" })
            {
                if (phase.TryGetProperty(name, out var value) && value.TryGetInt64(out var n)) bytes = n;
            }
        }

        return new UploadState(Graph.Text(body, "status_code"), Graph.Text(body, "status"), complete, bytes);
    }

    /// <summary>
    /// O arquivo não passou neste contêiner: refaz uma vez, em contêiner novo, com a cópia leve do vídeo (sobe mais
    /// rápido e no formato mais aceito). Se já foi com a cópia leve, ou não há como criá-la, a falha é definitiva.
    /// </summary>
    private async Task<PublishOutcome> RetryLighterOrFailAsync(PublishRequest request, string reason)
    {
        _uploads.TryRemove(request.PublicationId, out var info);
        if (compactor is null || info?.Light == true || _forceLight.ContainsKey(request.PublicationId))
        {
            _forceLight.TryRemove(request.PublicationId, out _);
            return PublishOutcome.Permanent(reason);
        }

        _forceLight[request.PublicationId] = true;
        await request.SaveExternalIdAsync("");
        return PublishOutcome.Transient($"{reason} Nada foi publicado; o envio será refeito com uma cópia mais leve do vídeo.");
    }

    /// <summary>Arquivo que sobe: o original, ou a cópia leve quando ele passa do limite e a cópia foi criada.</summary>
    private async Task<string> UploadPathAsync(string videoPath, CancellationToken ct)
    {
        var limit = options.Value.CompactAboveMb;
        if (compactor is null || limit <= 0 || new FileInfo(videoPath).Length <= limit * 1048576L) return videoPath;
        return await compactor.CompactAsync(videoPath, ct) ?? videoPath;
    }

    /// <summary>Abre o link temporário da capa. Nulo quando não há capa, ela já falhou ou o link não abriu.</summary>
    private async Task<string?> ShareCoverAsync(PublishRequest request, CancellationToken ct)
    {
        if (!options.Value.UseCover || files is null || request.ThumbnailPath is null || !File.Exists(request.ThumbnailPath)) return null;
        if (_withoutCover.ContainsKey(request.PublicationId)) return null;

        var share = await files.ShareAsync(request.PublicationId, request.ThumbnailPath, ct);
        if (share.Url is null) return null; // sem o link, o Reel sai com a capa automática

        _withCover[request.PublicationId] = true;
        return share.Url;
    }

    /// <summary>
    /// Capa por quadro do vídeo (thumb_offset): o momento mais parecido com a referência/thumbnail da pasta.
    /// Qualquer problema aqui = capa automática; o envio do Reel nunca depende disso.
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

    private Task StopCoverAsync(PublishRequest request) => files?.StopAsync(request.PublicationId) ?? Task.CompletedTask;
}

public static class MetaServiceCollectionExtensions
{
    public static IServiceCollection AddMetaConnectors(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<InstagramOptions>(configuration.GetSection(InstagramOptions.SectionName));
        // Envio do arquivo em um único pedido: o prazo precisa cobrir vídeos grandes em conexões lentas.
        // Sem log de pedidos HTTP, para que nenhum identificador de sessão vá para os logs.
        services.AddHttpClient(MetaAuth.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(30)).RemoveAllLoggers();
        services.AddSingleton<MetaAuth>();
        services.AddSingleton<FacebookConnector>();
        services.AddSingleton<InstagramConnector>();
        services.AddSingleton<IPlatformConnector>(sp => sp.GetRequiredService<FacebookConnector>());
        services.AddSingleton<IPlatformConnector>(sp => sp.GetRequiredService<InstagramConnector>());
        services.AddSingleton<Bast.Application.Performance.IPerformanceSource, InstagramMetrics>();

        // Threads: o token vai como parâmetro do pedido (é o formato documentado), então este cliente
        // também não registra pedidos, e os erros devolvidos nunca citam o endereço.
        services.AddHttpClient(ThreadsAuth.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(2)).RemoveAllLoggers();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ThreadsAuth>();
        services.AddSingleton<ThreadsConnector>(); // usa o IPublicFileShare registrado em AddBast
        services.AddSingleton<IPlatformConnector>(sp => sp.GetRequiredService<ThreadsConnector>());
        return services;
    }
}
