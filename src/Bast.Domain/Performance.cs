namespace Bast.Domain;

/// <summary>
/// Métricas de um vídeo publicado numa rede, num momento (histórico: uma linha por coleta). Só números que a
/// plataforma informou ou que o usuário digitou; o que não veio fica nulo ("não disponível"), nunca zero inventado.
/// </summary>
public sealed class PerformanceSnapshot
{
    public long Id { get; set; }
    public Guid VideoId { get; set; }

    /// <summary>Publicação de origem (nula na entrada manual de uma rede sem publicação automática, ex.: TikTok).</summary>
    public Guid? PublicationId { get; set; }

    public Platform Platform { get; set; }
    public DateTime CollectedAtUtc { get; set; }

    /// <summary>Horas desde a publicação no momento da coleta (para comparar vídeos de idades diferentes).</summary>
    public double AgeHours { get; set; }

    /// <summary>"api" ou "manual".</summary>
    public string Source { get; set; } = "api";

    public long? Views { get; set; }
    public long? Likes { get; set; }
    public long? Comments { get; set; }
    public long? Shares { get; set; }
    public long? Saves { get; set; }
    public long? SubscribersGained { get; set; }
    public long? Reach { get; set; }
    public long? Impressions { get; set; }

    /// <summary>CTR da thumbnail, em % (0–100).</summary>
    public double? Ctr { get; set; }

    public double? AverageViewSeconds { get; set; }

    /// <summary>Retenção média: % do vídeo assistido em média (0–100+).</summary>
    public double? AverageViewPercent { get; set; }

    public double? WatchMinutes { get; set; }

    /// <summary>O que a plataforma não informou nesta coleta e por quê.</summary>
    public string? Note { get; set; }
}
