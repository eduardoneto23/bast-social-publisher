using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace Bast.Connectors.Buffer;

public sealed class BufferOptions
{
    public const string SectionName = "Buffer";

    /// <summary>Endpoint GraphQL oficial (developers.buffer.com).</summary>
    public string ApiUrl { get; set; } = "https://api.buffer.com";

    /// <summary>Prazo de cada pedido à API. Estourar o prazo num envio = resultado incerto (nunca reenvio direto).</summary>
    public int RequestTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// O Bast é dono da agenda: o post é criado no horário do Bast com dueAt = agora + este atraso (modo customScheduled),
    /// dando tempo ao Buffer de buscar o vídeo pelo link temporário.
    /// </summary>
    public int DueDelaySeconds { get; set; } = 120;

    /// <summary>Intervalo das consultas de um post aceito pelo Buffer.</summary>
    public int PollSeconds { get; set; } = 120;

    /// <summary>Instagram: acima deste tamanho (MB) vai a cópia leve (mesma regra do conector Meta). 0 desliga.</summary>
    public int InstagramCompactAboveMb { get; set; } = 90;

    /// <summary>
    /// TikTok: acima deste tamanho (MB) vai a cópia leve (H.264 até 6 Mbps). O Buffer baixa o vídeo pelo túnel na hora de
    /// publicar; um arquivo de 120 MB pela internet de casa falhou no primeiro teste. 0 desliga.
    /// </summary>
    public int TikTokCompactAboveMb { get; set; } = 50;

    /// <summary>Instagram: o Reel também aparece no feed.</summary>
    public bool InstagramShareToFeed { get; set; } = true;

    /// <summary>
    /// A API do Buffer não aceita imagem de capa em vídeo (recusa <c>thumbnailUrl</c>); só deixa escolher um quadro do próprio
    /// vídeo (<c>metadata.thumbnailOffset</c>, em ms, para Instagram e TikTok). Ligado: o quadro mais parecido com a
    /// "referencia.png" da pasta (ou, sem ela, com a thumbnail) vira a capa. Desligado: capa automática da rede.
    /// </summary>
    public bool UseCoverFrame { get; set; } = true;
}

/// <summary>Como terminou um pedido à API do Buffer.</summary>
public enum BufferResult
{
    Ok,
    /// <summary>Chave ausente, inválida ou revogada (401 / UNAUTHORIZED). O pedido não foi executado.</summary>
    Unauthorized,
    /// <summary>Chave válida sem permissão (403 / FORBIDDEN). O pedido não foi executado.</summary>
    Forbidden,
    NotFound,
    /// <summary>429 / RATE_LIMIT_EXCEEDED. O pedido não foi executado (não consome a cota).</summary>
    RateLimited,
    /// <summary>Pedido recusado na validação (consulta inválida, 4xx). Não foi executado.</summary>
    Rejected,
    /// <summary>Sem conexão antes de enviar o pedido (DNS, conexão recusada, TLS). Não foi executado.</summary>
    NotSent,
    /// <summary>Timeout, queda no meio, 5xx, resposta ilegível, UNEXPECTED: o pedido PODE ter sido executado.</summary>
    Uncertain,
}

public sealed record BufferResponse(BufferResult Result, JsonNode? Data, string? Code = null, string? Message = null, TimeSpan? RetryAfter = null)
{
    public bool Ok => Result == BufferResult.Ok;
}

/// <summary>
/// Cliente GraphQL da API pública do Buffer (POST https://api.buffer.com, "Authorization: Bearer chave").
/// A chave nunca aparece em logs, mensagens de erro ou respostas (o cliente HTTP é registrado sem log de pedidos).
/// </summary>
public sealed class BufferClient(IHttpClientFactory httpFactory, IOptions<BufferOptions> options)
{
    public const string HttpClientName = "buffer";

    public async Task<BufferResponse> SendAsync(string apiKey, string query, object? variables, CancellationToken ct)
    {
        var http = httpFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, options.Value.ApiUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, options.Value.RequestTimeoutSeconds)));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new BufferResponse(BufferResult.Uncertain, null, Message: "O Buffer não respondeu dentro do prazo.");
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                                                  or HttpRequestError.SecureConnectionError)
        {
            return new BufferResponse(BufferResult.NotSent, null, Message: $"Sem conexão com o Buffer ({ex.HttpRequestError}).");
        }
        catch (HttpRequestException ex)
        {
            // Só o tipo do erro: a mensagem poderia citar detalhes do pedido.
            return new BufferResponse(BufferResult.Uncertain, null, Message: $"A conexão com o Buffer caiu durante o pedido ({ex.HttpRequestError}).");
        }

        using (response)
        {
            var retryAfter = RetryAfterOf(response);
            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return new BufferResponse(BufferResult.Uncertain, null, Message: "A resposta do Buffer foi interrompida.");
            }

            JsonNode? json = null;
            try
            {
                json = string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);
            }
            catch (JsonException)
            {
            }

            var (code, message) = FirstError(json);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    return new BufferResponse(BufferResult.Unauthorized, null, code ?? "UNAUTHORIZED", message ?? "A chave do Buffer foi recusada.");
                case HttpStatusCode.Forbidden:
                    return new BufferResponse(BufferResult.Forbidden, null, code ?? "FORBIDDEN", message ?? "A chave do Buffer não tem permissão.");
                case HttpStatusCode.TooManyRequests:
                    return new BufferResponse(BufferResult.RateLimited, null, code ?? "RATE_LIMIT_EXCEEDED", message ?? "Limite de requisições do Buffer.", retryAfter);
            }

            if ((int)response.StatusCode >= 500)
            {
                return new BufferResponse(BufferResult.Uncertain, null, code, $"Erro {(int)response.StatusCode} no Buffer.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new BufferResponse(BufferResult.Rejected, null, code, message ?? $"O Buffer recusou o pedido ({(int)response.StatusCode}).");
            }

            if (json is null)
            {
                return new BufferResponse(BufferResult.Uncertain, null, Message: "Resposta ilegível do Buffer.");
            }

            if (code is not null || json["errors"] is JsonArray { Count: > 0 })
            {
                var result = code switch
                {
                    "UNAUTHORIZED" => BufferResult.Unauthorized,
                    "FORBIDDEN" => BufferResult.Forbidden,
                    "NOT_FOUND" => BufferResult.NotFound,
                    "RATE_LIMIT_EXCEEDED" => BufferResult.RateLimited,
                    "UNEXPECTED" => BufferResult.Uncertain,
                    // Sem código: erro de validação da consulta (complexidade, campo inválido). Não foi executada.
                    null => BufferResult.Rejected,
                    _ => BufferResult.Uncertain,
                };
                return new BufferResponse(result, json["data"], code, message ?? "Erro informado pelo Buffer.", retryAfter);
            }

            return new BufferResponse(BufferResult.Ok, json["data"]);
        }
    }

    private static (string? Code, string? Message) FirstError(JsonNode? json)
    {
        if (json?["errors"] is not JsonArray { Count: > 0 } errors) return (null, null);
        var first = errors[0];
        return (first?["extensions"]?["code"]?.GetValue<string>(), first?["message"]?.GetValue<string>());
    }

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) return delta;
        if (header?.Date is { } date) return date - DateTimeOffset.UtcNow is { } wait && wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        if (response.Headers.TryGetValues("Retry-After", out var values)
            && int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return null;
    }

    // Consultas usadas (esquema conferido na referência oficial: developers.buffer.com/reference.md).

    public const string OrganizationsQuery = "query { account { organizations { id name } } }";

    public const string ChannelsQuery = """
        query Channels($input: ChannelsInput!) {
          channels(input: $input) {
            id name displayName service type isDisconnected isLocked isQueuePaused hasActiveMemberDevice
          }
        }
        """;

    public const string CreatePostMutation = """
        mutation CreatePost($input: CreatePostInput!) {
          createPost(input: $input) {
            __typename
            ... on PostActionSuccess { post { id status dueAt externalLink schedulingType } }
            ... on MutationError { message }
          }
        }
        """;

    public const string PostQuery = """
        query Post($input: PostInput!) {
          post(input: $input) {
            id status dueAt sentAt externalLink schedulingType notificationStatus error { message }
          }
        }
        """;

    public const string FindPostsQuery = """
        query FindPosts($input: PostsInput!) {
          posts(first: 20, input: $input) {
            edges { node { id text status createdAt dueAt externalLink schedulingType notificationStatus error { message } } }
          }
        }
        """;
}
