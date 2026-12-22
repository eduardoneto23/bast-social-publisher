using Bast.Domain;

namespace Bast.Application.Publishing;

public enum PublishOutcomeKind
{
    /// <summary>A plataforma confirmou a publicação.</summary>
    Published,
    /// <summary>Enviado; a plataforma ainda está processando. Consultar de novo depois.</summary>
    Processing,
    /// <summary>Falha temporária confirmada (nada foi publicado). Pode tentar de novo.</summary>
    Transient,
    /// <summary>Falha definitiva (vídeo rejeitado, permissão revogada). Não tentar de novo.</summary>
    Permanent,
    /// <summary>Não foi possível confirmar se a operação foi concluída.</summary>
    Unknown,
    /// <summary>Somente em consultas: a plataforma não tem registro da publicação, então repetir é seguro.</summary>
    NotFound,
    /// <summary>Credenciais recusadas (token expirado sem renovação, permissão revogada). Nada foi publicado; aguarda reconexão.</summary>
    AuthRequired,
    /// <summary>Sem conexão com a plataforma. Nada foi publicado; aguarda a internet voltar sem gastar tentativas.</summary>
    Offline,
    /// <summary>Depende de algo ainda não pronto (por exemplo, outra rede publicar antes). Nada foi publicado; espera sem gastar tentativas.</summary>
    Waiting,
    /// <summary>Publicação manual: o usuário avisou que não vai publicar nesta rede. Vira CANCELLED.</summary>
    Skipped,
    /// <summary>Aceito por um provedor de distribuição, que ainda vai publicar. Nunca é reenviado; só consultado.</summary>
    ProviderQueued,
    /// <summary>O provedor exige ação manual (lembrete no celular, aprovação). Nada é reenviado.</summary>
    ManualRequired,
    /// <summary>Sem como saber com segurança se publicou: bloqueia o reenvio até o usuário decidir.</summary>
    ReconciliationRequired,
}

public sealed record PublishOutcome(PublishOutcomeKind Kind, string? ExternalId = null, string? Url = null, string? Error = null, TimeSpan? RetryAfter = null, string? Warning = null,
    ErrorCategory? Category = null, string? ProviderStatus = null)
{
    public static PublishOutcome RateLimited(string error, TimeSpan? retryAfter) =>
        new(PublishOutcomeKind.Transient, Error: error, RetryAfter: retryAfter, Category: ErrorCategory.RateLimited);
    public static PublishOutcome Queued(string externalId, string? providerStatus, TimeSpan checkAfter) =>
        new(PublishOutcomeKind.ProviderQueued, externalId, RetryAfter: checkAfter, ProviderStatus: providerStatus);
    public static PublishOutcome Manual(string externalId, string reason, TimeSpan checkAfter, string? providerStatus = null) =>
        new(PublishOutcomeKind.ManualRequired, externalId, Error: reason, RetryAfter: checkAfter, ProviderStatus: providerStatus);
    public static PublishOutcome Blocked(string reason) => new(PublishOutcomeKind.ReconciliationRequired, Error: reason, Category: ErrorCategory.Unknown);

    public static PublishOutcome Published(string externalId, string? url) => new(PublishOutcomeKind.Published, externalId, url);
    public static PublishOutcome Processing(string externalId, TimeSpan? checkAfter = null) => new(PublishOutcomeKind.Processing, externalId, RetryAfter: checkAfter);
    public static PublishOutcome Transient(string error, TimeSpan? retryAfter = null) => new(PublishOutcomeKind.Transient, Error: error, RetryAfter: retryAfter);
    public static PublishOutcome Permanent(string error) => new(PublishOutcomeKind.Permanent, Error: error);
    public static PublishOutcome Unknown(string error) => new(PublishOutcomeKind.Unknown, Error: error);
    public static PublishOutcome NotFound(string? error = null) => new(PublishOutcomeKind.NotFound, Error: error);
    public static PublishOutcome AuthRequired(string error) => new(PublishOutcomeKind.AuthRequired, Error: error);
    public static PublishOutcome Offline(string error) => new(PublishOutcomeKind.Offline, Error: error);
    public static PublishOutcome Waiting(string reason, TimeSpan checkAfter) => new(PublishOutcomeKind.Waiting, Error: reason, RetryAfter: checkAfter);
    public static PublishOutcome Skipped(string reason) => new(PublishOutcomeKind.Skipped, Error: reason);
    /// <summary>Continua aguardando sem mexer no identificador gravado (que outro processo pode estar atualizando).</summary>
    public static PublishOutcome StillWaiting(TimeSpan checkAfter) => new(PublishOutcomeKind.Processing, RetryAfter: checkAfter);
}

/// <summary>Situação de outra rede do mesmo vídeo, no momento do pedido.</summary>
public sealed record SiblingPublication(Platform Platform, PublicationState State, string? ExternalId);

/// <param name="Text">Legenda integral (quebras de linha em LF).</param>
/// <param name="Title">Título, usado pelo YouTube.</param>
/// <param name="ExternalId">Identificador já gravado para esta publicação, se houver.</param>
/// <param name="SaveExternalIdAsync">Grava imediatamente um identificador recebido da plataforma (sessão de upload, contêiner),
/// antes de continuar, para que uma queda no meio do envio possa ser reconciliada.</param>
/// <param name="Siblings">As outras redes do mesmo vídeo. Para conectores que dependem de outra rede do mesmo vídeo (hoje nenhum).</param>
public sealed record PublishRequest(
    Guid PublicationId,
    string IdempotencyKey,
    string VideoPath,
    string? ThumbnailPath,
    string Text,
    string Title,
    string? ExternalId,
    Func<string, Task> SaveExternalIdAsync,
    IReadOnlyList<SiblingPublication>? Siblings = null);

/// <summary>Integração com uma plataforma. Cada rede tem a sua, independente das demais.</summary>
public interface IPlatformConnector
{
    Platform Platform { get; }

    /// <summary>Verdadeiro para o conector de simulação, que não envia nada a nenhuma rede.</summary>
    bool IsSimulation { get; }

    /// <summary>Falso enquanto a conta não estiver conectada: nada é agendado nem enviado para a plataforma.</summary>
    bool IsAvailable { get; }

    Task<PublishOutcome> PublishAsync(PublishRequest request, CancellationToken ct);

    /// <summary>Consulta a plataforma sobre uma publicação em processamento ou de resultado incerto.</summary>
    Task<PublishOutcome> CheckAsync(PublishRequest request, CancellationToken ct);
}

/// <summary>Conector que entrega por um provedor de distribuição com nome próprio (ex.: Buffer).</summary>
public interface IProviderConnector : IPlatformConnector
{
    /// <summary>Nome do provedor (ver <see cref="ProviderNames"/>).</summary>
    string Provider { get; }
}

/// <summary>
/// Conector que sabe dizer, pelo identificador gravado, se o provedor já aceitou o envio. Com o envio aceito,
/// o motor nunca chama <see cref="IPlatformConnector.PublishAsync"/> de novo, só <see cref="IPlatformConnector.CheckAsync"/>.
/// </summary>
public interface ISubmissionTracking
{
    bool IsSubmitted(string? externalId);

    /// <summary>
    /// O provedor aceitou o envio, mas o post terminou em erro definitivo sem nada publicado na rede. Uma nova tentativa
    /// pedida pelo usuário pode então ir por outro provedor.
    /// </summary>
    bool EndedWithoutPublishing(string? externalId) => false;
}

public static class ConnectorProviders
{
    /// <summary>Provedor de um conector: o declarado, ou o histórico da rede.</summary>
    public static string Of(IPlatformConnector connector) =>
        connector.IsSimulation ? ProviderNames.Simulation
        : connector is IProviderConnector p ? p.Provider
        : ProviderNames.DefaultFor(connector.Platform);
}

public interface IConnectorRegistry
{
    /// <summary>Conector escolhido para a rede (roteamento atual), se estiver disponível.</summary>
    IPlatformConnector? Get(Platform platform);
    IReadOnlyCollection<Platform> Available { get; }
    bool SimulationMode { get; }

    /// <summary>
    /// Conector de um provedor específico. Usado para publicações que já começaram por um provedor: elas
    /// continuam nele mesmo que o roteamento mude (o mesmo vídeo nunca sai por dois provedores).
    /// </summary>
    IPlatformConnector? Get(Platform platform, string? provider) =>
        Get(platform) is { } routed && (provider is null || ConnectorProviders.Of(routed) == provider) ? routed : null;

    /// <summary>Provedor escolhido hoje para a rede.</summary>
    string RoutedProvider(Platform platform) => Get(platform) is { } c ? ConnectorProviders.Of(c) : ProviderNames.DefaultFor(platform);
}

/// <summary>Escolha de provedor por rede, mantida em memória e carregada do banco (provider_settings).</summary>
public sealed class ProviderRouting
{
    private volatile ProviderSettings _settings = new();

    public ProviderSettings Settings => _settings;

    public void Load(ProviderSettings settings) => _settings = settings;

    public string ProviderFor(Platform platform) => _settings.ProviderFor(platform);
}

/// <summary>
/// Conectores reais registrados ou, no modo de simulação, o simulador para todas as plataformas.
/// Sem conector para uma plataforma, nada é agendado para ela.
/// </summary>
public sealed class ConnectorRegistry : IConnectorRegistry
{
    private readonly Dictionary<(Platform, string), IPlatformConnector> _connectors;
    private readonly ProviderRouting _routing;

    public ConnectorRegistry(IEnumerable<IPlatformConnector> connectors, BastOptions options, ProviderRouting? routing = null)
    {
        SimulationMode = options.SimulationMode;
        _routing = routing ?? new ProviderRouting();
        _connectors = SimulationMode
            ? Enum.GetValues<Platform>().ToDictionary(p => (p, ProviderNames.Simulation), p => (IPlatformConnector)new SimulatorConnector(p))
            : connectors.Where(c => !c.IsSimulation).ToDictionary(c => (c.Platform, ConnectorProviders.Of(c)));
    }

    public bool SimulationMode { get; }

    public IReadOnlyCollection<Platform> Available => Enum.GetValues<Platform>().Where(p => Get(p) is not null).ToList();

    /// <summary>
    /// O conector do provedor escolhido para a rede. Se ele não estiver disponível, a rede fica sem conector
    /// (aguarda): nunca troca sozinho para outro provedor.
    /// </summary>
    public IPlatformConnector? Get(Platform platform) => Get(platform, RoutedProvider(platform));

    public IPlatformConnector? Get(Platform platform, string? provider)
    {
        if (SimulationMode) provider = ProviderNames.Simulation;
        provider ??= RoutedProvider(platform);
        return _connectors.TryGetValue((platform, provider), out var connector) && connector.IsAvailable ? connector : null;
    }

    public string RoutedProvider(Platform platform) => SimulationMode ? ProviderNames.Simulation : _routing.ProviderFor(platform);

    /// <summary>Todos os conectores registrados (disponíveis ou não), para o painel.</summary>
    public IReadOnlyCollection<IPlatformConnector> All => _connectors.Values;
}

/// <summary>
/// Modo de simulação: percorre todo o fluxo sem publicar em nenhuma rede.
/// As publicações ficam marcadas como simuladas e sem link.
/// </summary>
public sealed class SimulatorConnector(Platform platform) : IPlatformConnector
{
    public Platform Platform => platform;
    public bool IsSimulation => true;
    public bool IsAvailable => true;

    public async Task<PublishOutcome> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        return PublishOutcome.Published($"simulacao-{request.IdempotencyKey}", null);
    }

    public Task<PublishOutcome> CheckAsync(PublishRequest request, CancellationToken ct) =>
        Task.FromResult(PublishOutcome.NotFound("Simulação: nenhuma publicação anterior registrada."));
}
