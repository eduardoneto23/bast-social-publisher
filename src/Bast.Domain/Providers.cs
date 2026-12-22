namespace Bast.Domain;

/// <summary>Nomes dos provedores de distribuição (quem efetivamente entrega o vídeo à rede).</summary>
public static class ProviderNames
{
    public const string Meta = "Meta";
    public const string Buffer = "Buffer";
    /// <summary>TikTok assistido: o vídeo chega pelo Telegram e o usuário posta no app.</summary>
    public const string Telegram = "Telegram";
    public const string YouTube = "YouTube";
    public const string Simulation = "Simulacao";

    /// <summary>Provedor histórico de cada rede (o que era usado antes do roteamento existir).</summary>
    public static string DefaultFor(Platform platform) => platform switch
    {
        Platform.TikTok => Telegram,
        Platform.YouTube => YouTube,
        _ => Meta,
    };

    /// <summary>Provedores que podem ser escolhidos para a rede. YouTube, Facebook e Threads não mudam.</summary>
    public static IReadOnlyList<string> ChoicesFor(Platform platform) => platform switch
    {
        Platform.TikTok => [Telegram, Buffer],
        Platform.Instagram => [Meta, Buffer],
        _ => [DefaultFor(platform)],
    };
}

/// <summary>Categoria de um erro, usada pela política de tentativas, pelo disjuntor e pelas métricas.</summary>
public enum ErrorCategory
{
    None,
    /// <summary>Falha passageira confirmada (5xx, erro interno do provedor): nada foi publicado.</summary>
    Transient,
    /// <summary>Limite de requisições (429). Respeita o Retry-After.</summary>
    RateLimited,
    /// <summary>Sem internet / conexão recusada antes de qualquer resposta.</summary>
    Network,
    /// <summary>Credencial recusada ou expirada: não tenta de novo até reconectar.</summary>
    Auth,
    /// <summary>Credencial válida sem permissão para a ação.</summary>
    Permission,
    /// <summary>Conteúdo recusado (formato, tamanho, legenda): não adianta repetir.</summary>
    InvalidContent,
    /// <summary>A plataforma recusou o arquivo depois de processar ("Request processing failed"): poucas tentativas, espaçadas.</summary>
    MediaRejected,
    /// <summary>Mídia ainda em processamento: só consulta, nunca reenvia.</summary>
    MediaProcessing,
    /// <summary>Canal desconectado, bloqueado ou sem publicação automática no provedor.</summary>
    ChannelUnavailable,
    /// <summary>Provedor fora do ar ou suspenso pelo disjuntor.</summary>
    ProviderUnavailable,
    /// <summary>Resultado incerto (timeout, resposta perdida): exige reconciliação.</summary>
    Unknown,
    /// <summary>Falha ao consultar o provedor. Não é falha de publicação.</summary>
    Monitoring,
}

/// <summary>Configuração dos provedores. Existe uma única linha (Id = 1).</summary>
public sealed class ProviderSettings
{
    public const int SingletonId = 1;
    public int Id { get; set; } = SingletonId;

    /// <summary>Quem entrega o TikTok: Telegram (assistido, padrão) ou Buffer (teste).</summary>
    public string TikTokProvider { get; set; } = ProviderNames.Telegram;

    /// <summary>Quem entrega o Instagram: Meta (conector atual, padrão) ou Buffer (experimental).</summary>
    public string InstagramProvider { get; set; } = ProviderNames.Meta;

    /// <summary>
    /// Depois de confirmar (duas consultas espaçadas) que o Buffer não tem o post de um envio incerto, liberar o reenvio
    /// sozinho. Desligado (padrão): a publicação fica bloqueada e o usuário decide no painel.
    /// </summary>
    public bool BufferAutoResendAfterVerifiedAbsence { get; set; }

    // Política de tentativas (por categoria). O limite geral continua sendo ScheduleSettings.MaxAttempts.
    public int BackoffBaseSeconds { get; set; } = 60;
    public int BackoffMaxMinutes { get; set; } = 60;
    /// <summary>Variação aleatória (determinística por publicação) somada à espera, em % (0 a 50).</summary>
    public int JitterPercent { get; set; } = 10;
    /// <summary>"Request processing failed" e semelhantes: no máximo estas tentativas, bem espaçadas.</summary>
    public int MediaRejectedMaxAttempts { get; set; } = 2;
    public int MediaRejectedBackoffMinutes { get; set; } = 20;

    // Disjuntor por provedor.
    public int BreakerFailureThreshold { get; set; } = 3;
    public int BreakerCooldownMinutes { get; set; } = 30;

    // Reconciliação de publicações presas (Uploading/Processing/Unknown/ProviderQueued).
    public int ReconcileMaxChecks { get; set; } = 60;
    public int ReconcileMaxHours { get; set; } = 12;

    public DateTime UpdatedAtUtc { get; set; }

    public string ProviderFor(Platform platform) => platform switch
    {
        Platform.TikTok => TikTokProvider,
        Platform.Instagram => InstagramProvider,
        _ => ProviderNames.DefaultFor(platform),
    };

    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (!ProviderNames.ChoicesFor(Platform.TikTok).Contains(TikTokProvider)) problems.Add("Provedor do TikTok inválido.");
        if (!ProviderNames.ChoicesFor(Platform.Instagram).Contains(InstagramProvider)) problems.Add("Provedor do Instagram inválido.");
        if (BackoffBaseSeconds is < 10 or > 3600) problems.Add("A espera base deve ficar entre 10 s e 1 h.");
        if (BackoffMaxMinutes is < 1 or > 1440) problems.Add("A espera máxima deve ficar entre 1 min e 24 h.");
        if (JitterPercent is < 0 or > 50) problems.Add("A variação deve ficar entre 0 e 50%.");
        if (MediaRejectedMaxAttempts is < 1 or > 10) problems.Add("As tentativas de mídia recusada devem ficar entre 1 e 10.");
        if (MediaRejectedBackoffMinutes is < 1 or > 1440) problems.Add("A espera de mídia recusada deve ficar entre 1 min e 24 h.");
        if (BreakerFailureThreshold is < 1 or > 50) problems.Add("O disjuntor deve abrir entre 1 e 50 falhas seguidas.");
        if (BreakerCooldownMinutes is < 1 or > 1440) problems.Add("A pausa do disjuntor deve ficar entre 1 min e 24 h.");
        if (ReconcileMaxChecks is < 5 or > 1000) problems.Add("As consultas de reconciliação devem ficar entre 5 e 1000.");
        if (ReconcileMaxHours is < 1 or > 168) problems.Add("O prazo de reconciliação deve ficar entre 1 h e 7 dias.");
        return problems;
    }
}

public enum CircuitState
{
    Closed,
    /// <summary>Suspenso: nenhum envio novo para o provedor até o fim da pausa.</summary>
    Open,
    /// <summary>Fim da pausa: um único envio de teste decide se volta ao normal.</summary>
    HalfOpen,
}

/// <summary>Saúde de um provedor (disjuntor e última validação da conexão). Uma linha por provedor.</summary>
public sealed class ProviderHealth
{
    public string Provider { get; set; } = "";
    public CircuitState Circuit { get; set; }
    /// <summary>Falhas seguidas de publicações DIFERENTES (uma publicação problemática não suspende o provedor).</summary>
    public int ConsecutiveFailures { get; set; }
    public Guid? LastFailedPublicationId { get; set; }
    public DateTime? OpenedAtUtc { get; set; }
    public DateTime? OpenUntilUtc { get; set; }
    /// <summary>Meia-abertura: quando começou o único envio de teste (nenhum outro sai até ele terminar).</summary>
    public DateTime? ProbeStartedAtUtc { get; set; }
    public string? LastError { get; set; }
    public DateTime? LastFailureAtUtc { get; set; }
    public DateTime? LastSuccessAtUtc { get; set; }
    /// <summary>Último "testar conexão" bem-sucedido.</summary>
    public DateTime? LastValidatedAtUtc { get; set; }
    public string? LastValidationError { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public enum PublishingEventKind
{
    /// <summary>Um reenvio foi evitado porque o provedor já tinha (ou podia ter) o conteúdo.</summary>
    DuplicatePrevented,
    /// <summary>Falha ao consultar o provedor (não é falha de publicação).</summary>
    MonitoringFailed,
    /// <summary>O provedor pediu ação manual (lembrete, aprovação).</summary>
    ManualActionRequired,
    /// <summary>O usuário resolveu à mão uma publicação bloqueada.</summary>
    ManualResolution,
    RetryBlocked,
    ReconciliationResolved,
    ReconciliationBlocked,
    CircuitOpened,
    CircuitClosed,
    ProviderAccepted,
    /// <summary>Publicação que ainda não tinha saído passou a outro provedor (o anterior comprovadamente não publicou).</summary>
    ProviderSwitched,
    /// <summary>Um alerta crítico foi enviado (Detail = chave do fato), para não repetir o mesmo aviso.</summary>
    AlertRaised,
}

/// <summary>Fato do envio guardado para métricas e auditoria (nunca contém tokens).</summary>
public sealed class PublishingEvent
{
    public Guid Id { get; set; }
    public DateTime AtUtc { get; set; }
    public PublishingEventKind Kind { get; set; }
    public Platform? Platform { get; set; }
    public string? Provider { get; set; }
    public Guid? PublicationId { get; set; }
    public string? Detail { get; set; }
}
