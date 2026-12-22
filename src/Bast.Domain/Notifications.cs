namespace Bast.Domain;

public enum NotificationKind
{
    /// <summary>Todas as publicações de um vídeo chegaram a um estado final.</summary>
    VideoFinished,
    /// <summary>Um envio ficou sem confirmação da plataforma.</summary>
    PublicationUnknown,
    AccountNeedsReauth,
    ImportIssue,
    /// <summary>Modo manual: o vídeo espera o usuário escolher o horário.</summary>
    TimeNeeded,
    Test,
    /// <summary>Produção: gravação recebida, job parado por espaço, falha ou revisão pedida.</summary>
    ProductionAlert,
    /// <summary>Radar de Conteúdo: resumo diário das sugestões, ou aviso de que a pesquisa falhou.</summary>
    RadarDaily,
    /// <summary>Estúdio de Ideias: gravação detectada, cena faltando, vídeo aguardando aprovação.</summary>
    StudioAlert,
    /// <summary>Alertas críticos do envio (provedor desconectado, disjuntor, publicação bloqueada), agrupados por ciclo.</summary>
    ProviderAlert,
    /// <summary>Runway (vídeo por IA): pedido pronto, recusado ou com erro.</summary>
    RunwayAlert,
}

/// <summary>
/// Aviso ao usuário. É gravado junto com a mudança que o causou e enviado depois por outro ciclo,
/// de modo que uma queda entre os dois passos não perde o aviso nem o envia em dobro.
/// </summary>
public sealed class Notification
{
    public Guid Id { get; set; }
    public NotificationKind Kind { get; set; }

    /// <summary>Quando preenchida, impede dois avisos sobre o mesmo fato.</summary>
    public string? DedupKey { get; set; }

    public string Text { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? SentAtUtc { get; set; }

    /// <summary>Aviso que não será enviado (canal não configurado ou aviso vencido).</summary>
    public DateTime? DiscardedAtUtc { get; set; }

    public int Attempts { get; set; }
    public DateTime? NextAttemptAtUtc { get; set; }
    public string? LastError { get; set; }
}
