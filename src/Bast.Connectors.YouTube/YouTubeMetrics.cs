using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Bast.Application.Performance;
using Bast.Application.Radar;
using Bast.Domain;

namespace Bast.Connectors.YouTube;

/// <summary>
/// Métricas dos vídeos do canal: visualizações, curtidas e comentários pela YouTube Data API (escopo
/// youtube.readonly, 1 unidade de cota a cada 50 vídeos) e, quando a conta autorizou yt-analytics.readonly,
/// retenção, tempo médio, minutos assistidos, compartilhamentos e inscritos pela YouTube Analytics API. O CTR da
/// thumbnail é pedido à Analytics API; se ela não informar, fica como não disponível. Só leitura.
/// </summary>
public sealed class YouTubeMetrics(IHttpClientFactory httpFactory, GoogleAuth auth) : IPerformanceSource
{
    private const string DataApi = "https://www.googleapis.com/youtube/v3/videos";
    private const string AnalyticsApi = "https://youtubeanalytics.googleapis.com/v2/reports";

    private bool? _ctrAvailable;

    public Platform Platform => Platform.YouTube;
    public bool IsAvailable => auth.IsConnected;

    public string Capabilities => !auth.IsConnected ? "YouTube não conectado."
        : auth.GrantedScopes is null ? "Visualizações, curtidas e comentários; retenção e inscritos dependem da permissão de Analytics (confirmada na próxima coleta)."
        : auth.HasScope(GoogleAuth.AnalyticsScope)
            ? "Visualizações, curtidas, comentários, retenção, tempo médio, compartilhamentos e inscritos" +
              (_ctrAvailable == false ? "; CTR da thumbnail não é informado pela API." : ".")
            : "Visualizações, curtidas e comentários. Para retenção, tempo médio, compartilhamentos e inscritos: Contas → YouTube → Conectar de novo (permissão de leitura do YouTube Analytics).";

    public async Task<MetricBatch> CollectAsync(IReadOnlyList<MetricRequest> requests, CancellationToken ct)
    {
        var token = await auth.GetAccessTokenAsync(ct);
        var results = requests.ToDictionary(r => r.ExternalId, r => new MetricResult(r.PublicationId));

        foreach (var chunk in requests.Chunk(50))
        {
            using var data = await GetAsync($"{DataApi}?part=statistics&id={string.Join(',', chunk.Select(c => Uri.EscapeDataString(c.ExternalId)))}", token, ct);
            foreach (var item in data.RootElement.GetProperty("items").EnumerateArray())
            {
                var id = item.GetProperty("id").GetString()!;
                if (!results.TryGetValue(id, out var r) || !item.TryGetProperty("statistics", out var s)) continue;
                results[id] = r with { Views = Number(s, "viewCount"), Likes = Number(s, "likeCount"), Comments = Number(s, "commentCount") };
            }
        }

        string? limitation = null;
        if (!auth.HasScope(GoogleAuth.AnalyticsScope))
        {
            limitation = "Retenção, tempo médio, compartilhamentos e inscritos: falta a permissão do YouTube Analytics (reconecte o YouTube em Contas).";
        }
        else
        {
            try { limitation = await AnalyticsAsync(requests, results, token, ct); }
            catch (YouTubeResearchException ex) { limitation = "Retenção e inscritos não vieram nesta coleta: " + ex.Message; }
        }

        return new(results.Values.ToList(), limitation);
    }

    /// <summary>Retenção, tempo médio, minutos, compartilhamentos e inscritos (e o CTR, se a API informar).</summary>
    private async Task<string?> AnalyticsAsync(IReadOnlyList<MetricRequest> requests, Dictionary<string, MetricResult> results, string token, CancellationToken ct)
    {
        {
            var start = requests.Min(r => r.PublishedAtUtc).AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var end = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var chunk in requests.Chunk(50))
            {
                var filter = "video==" + string.Join(',', chunk.Select(c => c.ExternalId));
                var url = $"{AnalyticsApi}?ids=channel%3D%3DMINE&startDate={start}&endDate={end}&dimensions=video&sort=-views&maxResults=200" +
                          "&metrics=views,estimatedMinutesWatched,averageViewDuration,averageViewPercentage,shares,subscribersGained" +
                          $"&filters={Uri.EscapeDataString(filter)}";
                using var report = await GetAsync(url, token, ct);
                foreach (var (id, row) in Rows(report))
                {
                    if (!results.TryGetValue(id, out var r)) continue;
                    results[id] = r with
                    {
                        WatchMinutes = Double(row, "estimatedMinutesWatched"),
                        AverageViewSeconds = Double(row, "averageViewDuration"),
                        AverageViewPercent = Double(row, "averageViewPercentage") is { } p ? Math.Round(p, 1) : null,
                        Shares = (long?)Double(row, "shares"),
                        SubscribersGained = (long?)Double(row, "subscribersGained"),
                    };
                }

                if (_ctrAvailable == false) continue;
                try
                {
                    var ctrUrl = $"{AnalyticsApi}?ids=channel%3D%3DMINE&startDate={start}&endDate={end}&dimensions=video&sort=-videoThumbnailImpressions&maxResults=200" +
                                 $"&metrics=videoThumbnailImpressions,videoThumbnailImpressionsClickRate&filters={Uri.EscapeDataString(filter)}";
                    using var ctr = await GetAsync(ctrUrl, token, ct);
                    _ctrAvailable = true;
                    foreach (var (id, row) in Rows(ctr))
                    {
                        if (!results.TryGetValue(id, out var r)) continue;
                        results[id] = r with
                        {
                            Impressions = (long?)Double(row, "videoThumbnailImpressions"),
                            Ctr = Double(row, "videoThumbnailImpressionsClickRate") is { } c ? Math.Round(c <= 1 ? c * 100 : c, 2) : null,
                        };
                    }
                }
                catch (YouTubeResearchException)
                {
                    _ctrAvailable = false; // a API não aceita as métricas de impressões: CTR fica "não disponível"
                }
            }

            return _ctrAvailable == false ? "CTR da thumbnail não é informado pela API do YouTube para este canal." : null;
        }
    }

    /// <summary>Linhas do relatório da Analytics API como (id do vídeo, coluna → valor).</summary>
    private static IEnumerable<(string Id, Dictionary<string, JsonElement> Row)> Rows(JsonDocument report)
    {
        var headers = report.RootElement.GetProperty("columnHeaders").EnumerateArray().Select(h => h.GetProperty("name").GetString()!).ToList();
        if (!report.RootElement.TryGetProperty("rows", out var rows)) yield break;
        foreach (var row in rows.EnumerateArray())
        {
            var values = row.EnumerateArray().ToList();
            var map = headers.Zip(values).ToDictionary(x => x.First, x => x.Second);
            if (map.TryGetValue("video", out var id) && id.GetString() is { } video) yield return (video, map);
        }
    }

    private static double? Double(Dictionary<string, JsonElement> row, string name) =>
        row.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static long? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    private async Task<JsonDocument> GetAsync(string url, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await httpFactory.CreateClient(GoogleAuth.HttpClientName).SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode == 401) auth.InvalidateAccessToken();
            var reason = body.Contains("quotaExceeded", StringComparison.Ordinal) ? "cota diária do YouTube esgotada"
                : (int)response.StatusCode is 401 or 403 ? "sem permissão para estas métricas"
                : $"HTTP {(int)response.StatusCode}";
            throw new YouTubeResearchException($"A API do YouTube recusou a consulta de métricas: {reason}.");
        }

        return JsonDocument.Parse(body);
    }
}
