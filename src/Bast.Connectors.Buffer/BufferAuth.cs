using System.Text.Json;
using System.Text.Json.Nodes;
using Bast.Application;
using Bast.Application.Publishing;
using Bast.Domain;

namespace Bast.Connectors.Buffer;

/// <summary>Canal (perfil de rede) conectado no Buffer.</summary>
public sealed record BufferChannel(
    string Id,
    string Service,
    string Name,
    string? DisplayName,
    string Type,
    bool IsDisconnected,
    bool IsLocked,
    bool IsQueuePaused,
    bool HasActiveMemberDevice)
{
    /// <summary>Rede do Bast que este canal atende (só TikTok e Instagram nesta fase).</summary>
    public Platform? Platform => Service switch
    {
        "tiktok" => Domain.Platform.TikTok,
        "instagram" => Domain.Platform.Instagram,
        _ => null,
    };

    /// <summary>
    /// Publicação automática possível. Pela documentação oficial: perfil pessoal do Instagram (type = profile) só aceita
    /// lembrete (notification); TikTok e demais contas do Instagram aceitam automatic.
    /// </summary>
    public bool SupportsAutomatic => !(Service == "instagram" && Type == "profile");

    /// <summary>Motivo para não usar o canal agora; nulo quando está utilizável.</summary>
    public string? Problem =>
        IsDisconnected ? "o canal está desconectado no Buffer (reconecte a rede lá)"
        : IsLocked ? "o canal está bloqueado no Buffer (limite do plano)"
        : IsQueuePaused ? "a fila do canal está pausada no Buffer"
        : null;

    public string Eligibility => Problem is not null ? "indisponivel" : SupportsAutomatic ? "automatico" : "somente_lembrete";
}

/// <summary>Dados da conexão (sem a chave). Ficam cifrados junto com a chave, fora do banco.</summary>
public sealed class BufferConnection
{
    public string? OrganizationId { get; set; }
    public string? OrganizationName { get; set; }
    public List<BufferOrganization> Organizations { get; set; } = [];
    public List<BufferChannel> Channels { get; set; } = [];
    public string? TikTokChannelId { get; set; }
    public string? InstagramChannelId { get; set; }
    public bool NeedsReauth { get; set; }
    public string? LastError { get; set; }
    public DateTime? LastValidatedAtUtc { get; set; }
    public DateTime ConnectedAtUtc { get; set; }

    public string? ChannelIdFor(Platform platform) => platform switch
    {
        Platform.TikTok => TikTokChannelId,
        Platform.Instagram => InstagramChannelId,
        _ => null,
    };
}

public sealed record BufferOrganization(string Id, string Name);

public sealed record BufferStatus(
    bool Configured,
    bool Connected,
    bool NeedsReauth,
    string? OrganizationId,
    string? OrganizationName,
    IReadOnlyList<BufferOrganization> Organizations,
    IReadOnlyList<BufferChannel> Channels,
    string? TikTokChannelId,
    string? InstagramChannelId,
    DateTime? LastValidatedAtUtc,
    string? LastError);

/// <summary>
/// Chave pessoal da API do Buffer (developers.buffer.com, "API Key", criada em publish.buffer.com/settings/api), guardada
/// pela DPAPI em SYSTEM\secrets. A chave nunca é devolvida pela API do painel nem gravada em logs.
/// </summary>
public sealed class BufferAuth(ISecretStore secrets, BufferClient client, TimeProvider time, ProviderReliability? reliability = null)
{
    internal const string KeySecret = "buffer.api-key";
    internal const string ConnectionSecret = "buffer.connection";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Lock _gate = new();
    private BufferConnection? _connection;
    private bool _loaded;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public BufferConnection? Connection
    {
        get
        {
            lock (_gate)
            {
                if (!_loaded)
                {
                    _loaded = true;
                    try
                    {
                        var raw = secrets.Get(ConnectionSecret);
                        _connection = raw is null ? null : JsonSerializer.Deserialize<BufferConnection>(raw, Json);
                    }
                    catch (Exception ex) when (ex is JsonException or PlatformNotSupportedException or System.Security.Cryptography.CryptographicException)
                    {
                        _connection = null;
                    }
                }

                return _connection;
            }
        }
    }

    public bool HasKey => secrets.Exists(KeySecret);

    /// <summary>Conectado, com organização escolhida e chave aceita na última vez.</summary>
    public bool IsConnected => HasKey && Connection is { OrganizationId: not null, NeedsReauth: false };

    internal string? ApiKey => secrets.Get(KeySecret);

    public BufferChannel? ChannelFor(Platform platform)
    {
        var connection = Connection;
        var id = connection?.ChannelIdFor(platform);
        return id is null ? null : connection!.Channels.FirstOrDefault(c => c.Id == id);
    }

    public BufferStatus Status
    {
        get
        {
            var c = Connection;
            return new BufferStatus(HasKey, IsConnected, c?.NeedsReauth ?? false, c?.OrganizationId, c?.OrganizationName,
                c?.Organizations ?? [], c?.Channels ?? [], c?.TikTokChannelId, c?.InstagramChannelId, c?.LastValidatedAtUtc, c?.LastError);
        }
    }

    /// <summary>Valida a chave no Buffer e guarda (só se for aceita). Devolve o erro, ou nulo.</summary>
    public async Task<string?> ConnectAsync(string apiKey, CancellationToken ct)
    {
        apiKey = apiKey.Trim();
        if (apiKey.Length is < 10 or > 500 || apiKey.Any(char.IsWhiteSpace)) return "Chave do Buffer em formato inválido.";

        var (organizations, error) = await ReadOrganizationsAsync(apiKey, ct);
        if (error is not null) return error;

        secrets.Set(KeySecret, apiKey);
        var connection = new BufferConnection { Organizations = organizations, ConnectedAtUtc = Now };
        if (organizations.Count == 1)
        {
            connection.OrganizationId = organizations[0].Id;
            connection.OrganizationName = organizations[0].Name;
        }

        Save(connection);
        return connection.OrganizationId is null ? null : await RefreshAsync(ct);
    }

    /// <summary>"Testar conexão": relê organizações e canais. Devolve o erro, ou nulo.</summary>
    public async Task<string?> RefreshAsync(CancellationToken ct)
    {
        var key = ApiKey;
        var connection = Connection;
        if (key is null || connection is null) return "O Buffer não está conectado.";

        var (organizations, error) = await ReadOrganizationsAsync(key, ct);
        if (error is null && connection.OrganizationId is { } orgId)
        {
            var response = await client.SendAsync(key, BufferClient.ChannelsQuery, new { input = new { organizationId = orgId } }, ct);
            if (response.Ok)
            {
                connection.Channels = (response.Data?["channels"] as JsonArray ?? []).Select(ParseChannel).OfType<BufferChannel>().ToList();
                // Escolha automática do canal quando só existe um da rede; uma escolha que sumiu é desfeita.
                connection.TikTokChannelId = Pick(connection, "tiktok", connection.TikTokChannelId);
                connection.InstagramChannelId = Pick(connection, "instagram", connection.InstagramChannelId);
            }
            else
            {
                error = Describe(response);
            }
        }

        if (error is null)
        {
            connection.Organizations = organizations;
            connection.NeedsReauth = false;
            connection.LastError = null;
            connection.LastValidatedAtUtc = Now;
        }
        else
        {
            connection.LastError = error;
        }

        Save(connection);
        if (reliability is not null)
        {
            await reliability.RecordValidationAsync(ProviderNames.Buffer, error, ct);
            if (error is null) await AlertChannelProblemsAsync(connection, ct);
        }

        return error;
    }

    public async Task<string?> SelectAsync(string? organizationId, string? tiktokChannelId, string? instagramChannelId, CancellationToken ct)
    {
        var connection = Connection;
        if (connection is null) return "O Buffer não está conectado.";
        if (organizationId is not null)
        {
            var organization = connection.Organizations.FirstOrDefault(o => o.Id == organizationId);
            if (organization is null) return "Organização não encontrada.";
            if (connection.OrganizationId != organizationId)
            {
                connection.OrganizationId = organization.Id;
                connection.OrganizationName = organization.Name;
                connection.Channels = [];
                connection.TikTokChannelId = connection.InstagramChannelId = null;
                Save(connection);
                var error = await RefreshAsync(ct);
                if (error is not null) return error;
                connection = Connection!;
            }
        }

        string? Valid(string? id, string service) =>
            id is null ? null : connection.Channels.FirstOrDefault(c => c.Id == id && c.Service == service)?.Id ?? throw new ArgumentException();
        try
        {
            if (tiktokChannelId is not null) connection.TikTokChannelId = tiktokChannelId == "" ? null : Valid(tiktokChannelId, "tiktok");
            if (instagramChannelId is not null) connection.InstagramChannelId = instagramChannelId == "" ? null : Valid(instagramChannelId, "instagram");
        }
        catch (ArgumentException)
        {
            return "Canal não encontrado nesta organização (ou de outra rede).";
        }

        Save(connection);
        return null;
    }

    public void Disconnect()
    {
        secrets.Delete(KeySecret);
        secrets.Delete(ConnectionSecret);
        lock (_gate)
        {
            _connection = null;
            _loaded = true;
        }
    }

    /// <summary>A chave foi recusada durante o uso: para de enviar e avisa (uma vez por mudança de situação).</summary>
    public async Task MarkNeedsReauthAsync(string error, CancellationToken ct)
    {
        var connection = Connection;
        if (connection is null) return;
        var changed = !connection.NeedsReauth;
        connection.NeedsReauth = true;
        connection.LastError = error;
        Save(connection);
        if (changed && reliability is not null)
        {
            await reliability.RaiseAlertAsync($"buffer-reauth:{Now:yyyyMMddHH}", ProviderAlerts.ProviderDisconnected(ProviderNames.Buffer,
                $"a chave foi recusada ou expirou ({error})."), ct);
        }
    }

    /// <summary>Canal indisponível (desconectado, bloqueado, fila pausada): avisa uma vez por dia.</summary>
    public async Task AlertChannelAsync(Platform platform, string problem, CancellationToken ct)
    {
        if (reliability is null) return;
        await reliability.RaiseAlertAsync($"buffer-channel:{platform}:{problem.GetHashCode():x}:{Now:yyyyMMdd}",
            ProviderAlerts.ChannelUnavailable(ProviderNames.Buffer, platform, problem), ct);
    }

    private async Task AlertChannelProblemsAsync(BufferConnection connection, CancellationToken ct)
    {
        foreach (var platform in new[] { Platform.TikTok, Platform.Instagram })
        {
            if (ChannelFor(platform)?.Problem is { } problem) await AlertChannelAsync(platform, problem, ct);
        }
    }

    private async Task<(List<BufferOrganization> Organizations, string? Error)> ReadOrganizationsAsync(string key, CancellationToken ct)
    {
        var response = await client.SendAsync(key, BufferClient.OrganizationsQuery, null, ct);
        if (!response.Ok)
        {
            if (response.Result == BufferResult.Unauthorized) await MarkNeedsReauthAsync(Describe(response), ct);
            return ([], Describe(response));
        }

        var list = (response.Data?["account"]?["organizations"] as JsonArray ?? [])
            .Select(o => o?["id"]?.GetValue<string>() is { } id ? new BufferOrganization(id, o["name"]?.GetValue<string>() ?? id) : null)
            .OfType<BufferOrganization>().ToList();
        return list.Count == 0 ? ([], "A conta do Buffer não tem nenhuma organização.") : (list, null);
    }

    private static string? Pick(BufferConnection connection, string service, string? current)
    {
        var candidates = connection.Channels.Where(c => c.Service == service).ToList();
        if (current is not null && candidates.Any(c => c.Id == current)) return current;
        return candidates.Count == 1 ? candidates[0].Id : null;
    }

    internal static BufferChannel? ParseChannel(JsonNode? node)
    {
        if (node?["id"]?.GetValue<string>() is not { } id) return null;
        string Text(string name) => node[name]?.GetValue<string>() ?? "";
        bool Flag(string name) => node[name]?.GetValue<bool>() ?? false;
        return new BufferChannel(id, Text("service"), Text("name"), node["displayName"]?.GetValue<string>(), Text("type"),
            Flag("isDisconnected"), Flag("isLocked"), Flag("isQueuePaused"), Flag("hasActiveMemberDevice"));
    }

    internal static string Describe(BufferResponse response) => response.Result switch
    {
        BufferResult.Unauthorized => "O Buffer recusou a chave (inválida, revogada ou expirada).",
        BufferResult.Forbidden => "A chave do Buffer não tem permissão para esta ação.",
        BufferResult.RateLimited => $"Limite de requisições do Buffer; tente em {(int)(response.RetryAfter?.TotalMinutes ?? 15)} min.",
        BufferResult.NotSent => response.Message ?? "Sem conexão com o Buffer.",
        _ => response.Message ?? "Erro do Buffer.",
    };

    private void Save(BufferConnection connection)
    {
        secrets.Set(ConnectionSecret, JsonSerializer.Serialize(connection, Json));
        lock (_gate)
        {
            _connection = connection;
            _loaded = true;
        }
    }
}
