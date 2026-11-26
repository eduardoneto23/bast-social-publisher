using System.Text.Json;
using Bast.Application.Performance;
using Bast.Domain;

namespace Bast.Connectors.Meta;

/// <summary>
/// Métricas dos Reels publicados: curtidas e comentários pelos campos da mídia e, com a permissão
/// instagram_manage_insights, visualizações, alcance, compartilhamentos, salvamentos e tempo médio assistido pelos
/// insights. Só leitura: um erro de permissão aqui nunca marca a conta para reconectar (a publicação continua).
/// </summary>
public sealed class InstagramMetrics(IHttpClientFactory httpFactory, MetaAuth auth) : MetaConnectorBase(httpFactory, auth), IPerformanceSource
{
    private static readonly string[] FullMetrics = ["views", "reach", "likes", "comments", "shares", "saved", "ig_reels_avg_watch_time"];
    private static readonly string[] CoreMetrics = ["reach", "likes", "comments", "shares", "saved"];

    private string? _lastLimitation;

    public Platform Platform => Platform.Instagram;
    public bool IsAvailable => Auth.Connection?.InstagramUserId is not null;

    public string Capabilities => !IsAvailable ? "Instagram não conectado."
        : _lastLimitation ?? "Visualizações, alcance, curtidas, comentários, compartilhamentos, salvamentos e tempo médio assistido.";

    public async Task<MetricBatch> CollectAsync(IReadOnlyList<MetricRequest> requests, CancellationToken ct)
    {
        var connection = Auth.Connection ?? throw new InvalidOperationException("Instagram não conectado.");
        var results = new List<MetricResult>();
        string? limitation = null;
        foreach (var request in requests)
        {
            var media = await SendAsync(HttpMethod.Get, $"{Graph.Api}/{Uri.EscapeDataString(request.ExternalId)}?fields=like_count,comments_count",
                connection.PageToken, null, ct);
            if (media.Error is not null)
            {
                if (media.Error.IsRateLimit) { limitation = "Limite de consultas da Meta atingido; o resto fica para a próxima coleta."; break; }
                continue; // mídia apagada ou inacessível: sem números desta vez
            }

            var result = new MetricResult(request.PublicationId)
            {
                Likes = Long(media.Body, "like_count"),
                Comments = Long(media.Body, "comments_count"),
            };

            var (values, error) = await InsightsAsync(request.ExternalId, connection.PageToken, FullMetrics, ct);
            if (error is { Code: 100 }) (values, error) = await InsightsAsync(request.ExternalId, connection.PageToken, CoreMetrics, ct);
            if (error is not null)
            {
                limitation = error.IsPermission
                    ? "Insights do Instagram sem permissão (instagram_manage_insights): só curtidas e comentários. Adicione a permissão no app da Meta e gere o token de novo."
                    : $"Insights do Instagram indisponíveis: {error.Message}";
            }
            else
            {
                result = result with
                {
                    Views = values.GetValueOrDefault("views"),
                    Reach = values.GetValueOrDefault("reach"),
                    Likes = values.GetValueOrDefault("likes") ?? result.Likes,
                    Comments = values.GetValueOrDefault("comments") ?? result.Comments,
                    Shares = values.GetValueOrDefault("shares"),
                    Saves = values.GetValueOrDefault("saved"),
                    AverageViewSeconds = values.GetValueOrDefault("ig_reels_avg_watch_time") is { } ms ? Math.Round(ms / 1000.0, 1) : null,
                };
            }

            results.Add(result);
        }

        _lastLimitation = limitation;
        return new(results, limitation);
    }

    private async Task<(Dictionary<string, long?> Values, Graph.Error? Error)> InsightsAsync(string mediaId, string token, string[] metrics, CancellationToken ct)
    {
        var (body, error, _) = await SendAsync(HttpMethod.Get,
            $"{Graph.Api}/{Uri.EscapeDataString(mediaId)}/insights?metric={string.Join(',', metrics)}", token, null, ct);
        var values = new Dictionary<string, long?>();
        if (error is not null) return (values, error);
        if (!body.TryGetProperty("data", out var data)) return (values, null);
        foreach (var item in data.EnumerateArray())
        {
            var name = item.GetProperty("name").GetString()!;
            long? value = null;
            if (item.TryGetProperty("values", out var list) && list.GetArrayLength() > 0 && list[0].TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number)
            {
                value = (long)v.GetDouble();
            }
            else if (item.TryGetProperty("total_value", out var total) && total.TryGetProperty("value", out var t) && t.ValueKind == JsonValueKind.Number)
            {
                value = (long)t.GetDouble();
            }

            values[name] = value;
        }

        return (values, null);
    }

    private static long? Long(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
}
