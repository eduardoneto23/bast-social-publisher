using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Bast.Connectors.Runway;

public sealed class RunwayOptions
{
    public const string SectionName = "Runway";

    /// <summary>Endereço da API do Runway para desenvolvedores.</summary>
    public string BaseUrl { get; set; } = "https://api.dev.runwayml.com";

    /// <summary>Versão da API (cabeçalho X-Runway-Version).</summary>
    public string ApiVersion { get; set; } = "2024-11-06";

    /// <summary>Teto de créditos de um pedido (1 crédito = US$ 0,01). Pedido mais caro é recusado antes de ir ao Runway.</summary>
    public int MaxCreditsPerRequest { get; set; } = 300;

    /// <summary>Teto de créditos por dia somando todos os pedidos. Zero desliga o Runway.</summary>
    public int DailyCredits { get; set; } = 600;

    /// <summary>Intervalo entre consultas de uma tarefa (o Runway não atualiza mais rápido que 5 s).</summary>
    public int PollSeconds { get; set; } = 10;

    /// <summary>Tarefa que não termina nesse prazo vira erro (sem pedir de novo).</summary>
    public int TaskTimeoutMinutes { get; set; } = 180;
}

/// <summary>Falha ao falar com o Runway. <see cref="Retryable"/>: tentar de novo mais tarde resolve.</summary>
public class RunwayException(string message, bool retryable, bool reached) : Exception(message.TrimEnd('.'))
{
    public bool Retryable { get; } = retryable;

    /// <summary>O Runway respondeu (com erro). Falso quando a conexão caiu sem resposta: o resultado é desconhecido.</summary>
    public bool Reached { get; } = reached;
}

/// <summary>O Runway recusou a chave da API.</summary>
public sealed class RunwayAuthException(string message) : RunwayException(message, retryable: false, reached: true);

public sealed record RunwayUpload(string UploadUrl, IReadOnlyList<KeyValuePair<string, string>> Fields, string RunwayUri);

public sealed record RunwayTaskCreated(string Id, double? EstimatedCredits);

public sealed record RunwayTask(string Id, string Status, IReadOnlyList<string> Output, string? Failure, string? FailureCode,
    double? Progress, double? Cost)
{
    public bool Finished => Status is "SUCCEEDED" or "FAILED" or "CANCELLED";
}

/// <summary>
/// Cliente HTTP da API do Runway (sem SDK). A chave vai só no cabeçalho dos pedidos à API, nunca no envio do arquivo
/// (endereço assinado de armazenamento) nem em log.
/// </summary>
public sealed class RunwayClient(IHttpClientFactory httpFactory, IOptions<RunwayOptions> options)
{
    public const string HttpClientName = "runway";
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(20);

    private RunwayOptions Options => options.Value;

    /// <summary>Saldo de créditos da organização; também confere se a chave vale.</summary>
    public async Task<double?> GetCreditBalanceAsync(string apiKey, CancellationToken ct)
    {
        var json = await SendAsync(apiKey, HttpMethod.Get, "/v1/organization", null, ct);
        return json.TryGetProperty("creditBalance", out var balance) && balance.ValueKind == JsonValueKind.Number ? balance.GetDouble() : null;
    }

    /// <summary>Envio temporário (vale 24 h): devolve o endereço runway:// para usar no pedido.</summary>
    public async Task<string> UploadAsync(string apiKey, string path, CancellationToken ct)
    {
        var json = await SendAsync(apiKey, HttpMethod.Post, "/v1/uploads", new { filename = Path.GetFileName(path), type = "ephemeral" }, ct);
        var upload = new RunwayUpload(
            json.GetProperty("uploadUrl").GetString()!,
            json.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object
                ? fields.EnumerateObject().Select(f => new KeyValuePair<string, string>(f.Name, f.Value.ToString())).ToList()
                : [],
            json.GetProperty("runwayUri").GetString()!);

        using var form = new MultipartFormDataContent();
        foreach (var (key, value) in upload.Fields)
        {
            var field = new StringContent(value);
            field.Headers.ContentType = null;
            form.Add(field, key);
        }

        await using var stream = File.OpenRead(path);
        var file = new StreamContent(stream);
        file.Headers.ContentType = new MediaTypeHeaderValue(ContentType(path));
        form.Add(file, "file", Path.GetFileName(path));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TransferTimeout);
        var http = httpFactory.CreateClient(HttpClientName);
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsync(upload.UploadUrl, form, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // O envio do arquivo não cobra nada: pode ser refeito do zero (novo endereço).
            throw new RunwayException($"o envio do arquivo para o Runway caiu ({ex.GetType().Name}).", retryable: true, reached: true);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new RunwayException($"o Runway recusou o arquivo (HTTP {(int)response.StatusCode}).",
                    retryable: (int)response.StatusCode >= 500, reached: true);
            }
        }

        return upload.RunwayUri;
    }

    /// <summary>Cria a tarefa de geração (text_to_video, image_to_video ou video_to_video).</summary>
    public async Task<RunwayTaskCreated> CreateTaskAsync(string apiKey, string endpoint, object body, CancellationToken ct)
    {
        var json = await SendAsync(apiKey, HttpMethod.Post, "/v1/" + endpoint, body, ct);
        double? estimate = json.TryGetProperty("estimatedCost", out var cost) && cost.ValueKind == JsonValueKind.Object
                           && cost.TryGetProperty("credits", out var credits) && credits.ValueKind == JsonValueKind.Number
            ? credits.GetDouble()
            : null;
        return new RunwayTaskCreated(json.GetProperty("id").GetString()!, estimate);
    }

    public async Task<RunwayTask> GetTaskAsync(string apiKey, string id, CancellationToken ct)
    {
        var json = await SendAsync(apiKey, HttpMethod.Get, "/v1/tasks/" + Uri.EscapeDataString(id), null, ct);
        var output = json.TryGetProperty("output", out var o) && o.ValueKind == JsonValueKind.Array
            ? o.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];
        return new RunwayTask(
            json.GetProperty("id").GetString()!,
            json.GetProperty("status").GetString() ?? "",
            output,
            Text(json, "failure"),
            Text(json, "failureCode"),
            Number(json, "progress"),
            json.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Object ? Number(cost, "credits") : null);
    }

    /// <summary>Baixa um resultado (endereço temporário do Runway, sem a chave) para o arquivo de destino.</summary>
    public async Task DownloadAsync(string url, string target, CancellationToken ct)
    {
        var partial = target + ".part";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TransferTimeout);
        var http = httpFactory.CreateClient(HttpClientName);
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new RunwayException($"não foi possível baixar o resultado (HTTP {(int)response.StatusCode}).", retryable: true, reached: true);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using (var file = File.Create(partial))
            {
                await response.Content.CopyToAsync(file, timeout.Token);
            }

            File.Move(partial, target, overwrite: true);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            File.Delete(partial);
            throw new RunwayException($"o download do resultado caiu ({ex.GetType().Name}).", retryable: true, reached: true);
        }
    }

    private async Task<JsonElement> SendAsync(string apiKey, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, Options.BaseUrl.TrimEnd('/') + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Add("X-Runway-Version", Options.ApiVersion);
        if (body is not null) request.Content = JsonContent.Create(body);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ApiTimeout);
        var http = httpFactory.CreateClient(HttpClientName);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new RunwayException($"sem resposta do Runway ({ex.GetType().Name}).", retryable: true, reached: false);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                return string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
            }

            var message = ErrorMessage(text);
            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.Unauthorized) throw new RunwayAuthException("o Runway recusou a chave da API" + Suffix(message));
            var retryable = status is 429 or 502 or 503 or 504 or 500;
            var what = status == 429 ? "limite de pedidos do Runway atingido" : $"o Runway respondeu HTTP {status}";
            throw new RunwayException(what + Suffix(message), retryable, reached: true);
        }
    }

    private static string Suffix(string? message) => string.IsNullOrWhiteSpace(message) ? "." : $": {message}";

    private static string? ErrorMessage(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error))
            {
                var message = error.ValueKind == JsonValueKind.String ? error.GetString() : error.ToString();
                return message is { Length: > 300 } ? message[..300] : message;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Number(JsonElement json, string name) =>
        json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    internal static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".mov" => "video/quicktime",
        ".webm" => "video/webm",
        _ => "video/mp4",
    };
}
