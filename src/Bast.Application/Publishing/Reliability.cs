using System.Security.Cryptography;
using System.Text;
using Bast.Application.Persistence;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;

namespace Bast.Application.Publishing;

/// <summary>Dá uma categoria ao resultado de um conector que não informou a sua.</summary>
public static class ErrorClassifier
{
    public static ErrorCategory Classify(PublishOutcome outcome)
    {
        if (outcome.Category is { } explicitCategory) return explicitCategory;
        return outcome.Kind switch
        {
            PublishOutcomeKind.Published or PublishOutcomeKind.Processing or PublishOutcomeKind.ProviderQueued or PublishOutcomeKind.Skipped => ErrorCategory.None,
            PublishOutcomeKind.ManualRequired => ErrorCategory.ChannelUnavailable,
            PublishOutcomeKind.Permanent => ErrorCategory.InvalidContent,
            PublishOutcomeKind.AuthRequired => ErrorCategory.Auth,
            PublishOutcomeKind.Offline => ErrorCategory.Network,
            PublishOutcomeKind.Waiting => ErrorCategory.None,
            PublishOutcomeKind.Unknown or PublishOutcomeKind.ReconciliationRequired => ErrorCategory.Unknown,
            PublishOutcomeKind.Transient when IsMediaRejected(outcome.Error) => ErrorCategory.MediaRejected,
            _ => ErrorCategory.Transient,
        };
    }

    /// <summary>A plataforma processou e recusou o arquivo (caso visto no Instagram): repetir logo não adianta.</summary>
    public static bool IsMediaRejected(string? error) =>
        error is not null && (error.Contains("Request processing failed", StringComparison.OrdinalIgnoreCase)
                              || error.Contains("ProcessingFailedError", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Decisão da política de tentativas.</summary>
/// <param name="Retry">Falso = parar (falha definitiva).</param>
/// <param name="Delay">Espera até a próxima tentativa.</param>
/// <param name="CountsAttempt">Falso = a espera não gasta tentativa (condição externa, limite de requisições).</param>
public sealed record RetryDecision(bool Retry, TimeSpan Delay, bool CountsAttempt, string? StopReason = null)
{
    public static RetryDecision Stop(string reason) => new(false, TimeSpan.Zero, true, reason);
}

/// <summary>
/// Política central de tentativas, por categoria de erro. Só é consultada para falhas COMPROVADAS
/// (nada foi publicado): resultado incerto nunca chega aqui; vai para a reconciliação.
/// </summary>
public static class RetryPolicy
{
    public static RetryDecision Decide(ErrorCategory category, int attemptCount, int maxAttempts, TimeSpan? retryAfter, Guid publicationId, ProviderSettings settings)
    {
        switch (category)
        {
            case ErrorCategory.Auth or ErrorCategory.Permission or ErrorCategory.InvalidContent:
                return RetryDecision.Stop("Erro que não se resolve repetindo.");

            case ErrorCategory.MediaProcessing or ErrorCategory.Unknown:
                // Nunca reenviar: o conteúdo pode estar na plataforma. Quem decide é a reconciliação.
                return RetryDecision.Stop("Resultado incerto: reenvio bloqueado.");

            case ErrorCategory.RateLimited:
            {
                // O pedido recusado por limite não foi executado: espera o prazo informado (mais variação), sem gastar tentativa.
                var wait = retryAfter ?? TimeSpan.FromMinutes(15);
                return new RetryDecision(true, wait + Jitter(wait, publicationId, attemptCount, settings), CountsAttempt: false);
            }

            case ErrorCategory.MediaRejected:
            {
                if (attemptCount >= Math.Min(settings.MediaRejectedMaxAttempts, maxAttempts))
                {
                    return RetryDecision.Stop($"A plataforma recusou o arquivo {attemptCount} vez(es); parado para não insistir.");
                }

                var wait = TimeSpan.FromMinutes(settings.MediaRejectedBackoffMinutes * Math.Pow(2, Math.Clamp(attemptCount - 1, 0, 6)));
                return new RetryDecision(true, wait + Jitter(wait, publicationId, attemptCount, settings), CountsAttempt: true);
            }

            default:
            {
                if (attemptCount >= maxAttempts) return RetryDecision.Stop($"Limite de {maxAttempts} tentativas atingido.");
                if (retryAfter is { } informed) return new RetryDecision(true, informed, CountsAttempt: true);
                var wait = Backoff(attemptCount, settings);
                return new RetryDecision(true, wait + Jitter(wait, publicationId, attemptCount, settings), CountsAttempt: true);
            }
        }
    }

    /// <summary>Espera exponencial: base, 2x, 4x... limitada ao máximo configurado.</summary>
    public static TimeSpan Backoff(int attempt, ProviderSettings settings)
    {
        var seconds = settings.BackoffBaseSeconds * Math.Pow(2, Math.Clamp(attempt - 1, 0, 16));
        return TimeSpan.FromSeconds(Math.Min(seconds, settings.BackoffMaxMinutes * 60.0));
    }

    /// <summary>
    /// Variação somada à espera, de 0 até JitterPercent. Derivada da publicação e da tentativa (estável depois de
    /// um reinício e reproduzível nos testes), mas diferente entre publicações, o que espalha os envios.
    /// </summary>
    public static TimeSpan Jitter(TimeSpan wait, Guid publicationId, int attempt, ProviderSettings settings)
    {
        if (settings.JitterPercent <= 0) return TimeSpan.Zero;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{publicationId:N}:{attempt}"));
        var fraction = BitConverter.ToUInt32(hash, 0) / (double)uint.MaxValue;
        return TimeSpan.FromMilliseconds(wait.TotalMilliseconds * settings.JitterPercent / 100.0 * fraction);
    }
}

/// <summary>
/// Configuração dos provedores, disjuntor por provedor, eventos (métricas e auditoria) e alertas críticos.
/// Tudo no banco: sobrevive a reinícios.
/// </summary>
public sealed class ProviderReliability(IDbContextFactory<BastDbContext> factory, TimeProvider time, ProviderRouting routing)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public ProviderRouting Routing => routing;

    /// <summary>Lê a configuração (cria a linha padrão na primeira vez) e atualiza o roteamento em memória.</summary>
    public async Task<ProviderSettings> LoadSettingsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var settings = await db.ProviderSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == ProviderSettings.SingletonId, ct);
        if (settings is null)
        {
            settings = new ProviderSettings { UpdatedAtUtc = Now };
            db.ProviderSettings.Add(settings);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Outro ciclo criou ao mesmo tempo: usa a dele.
                await using var again = await factory.CreateDbContextAsync(ct);
                settings = await again.ProviderSettings.AsNoTracking().FirstAsync(s => s.Id == ProviderSettings.SingletonId, ct);
            }
        }

        routing.Load(settings);
        return settings;
    }

    /// <summary>Grava a configuração. Devolve os problemas encontrados (vazio = salvo).</summary>
    public async Task<IReadOnlyList<string>> SaveSettingsAsync(Action<ProviderSettings> change, CancellationToken ct)
    {
        await LoadSettingsAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var settings = await db.ProviderSettings.FirstAsync(s => s.Id == ProviderSettings.SingletonId, ct);
        change(settings);
        var problems = settings.Validate();
        if (problems.Count > 0) return problems;
        settings.UpdatedAtUtc = Now;
        await db.SaveChangesAsync(ct);
        routing.Load(settings);
        return [];
    }

    public async Task<ProviderHealth> GetHealthAsync(string provider, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ProviderHealth.AsNoTracking().FirstOrDefaultAsync(h => h.Provider == provider, ct)
               ?? new ProviderHealth { Provider = provider };
    }

    public async Task<IReadOnlyList<ProviderHealth>> GetAllHealthAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ProviderHealth.AsNoTracking().ToListAsync(ct);
    }

    /// <summary>
    /// Disjuntor: pode enviar agora por este provedor? Aberto = não (devolve até quando). Fim da pausa = meia-abertura,
    /// em que um único envio de teste é liberado.
    /// </summary>
    public async Task<(bool Allowed, DateTime? RetryAtUtc, string? Reason)> TryAcquireSendAsync(string provider, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var health = await db.ProviderHealth.FirstOrDefaultAsync(h => h.Provider == provider, ct);
        if (health is null || health.Circuit == CircuitState.Closed) return (true, null, null);

        var now = Now;
        if (health.Circuit == CircuitState.Open)
        {
            if (health.OpenUntilUtc > now) return (false, health.OpenUntilUtc, Suspended(provider, health));
            health.Circuit = CircuitState.HalfOpen;
            health.ProbeStartedAtUtc = null;
        }

        // Meia-abertura: só um envio de teste por vez (um teste que ficou sem resposta libera outro depois de 30 min).
        if (health.ProbeStartedAtUtc is { } probe && now - probe < TimeSpan.FromMinutes(30))
        {
            return (false, probe + TimeSpan.FromMinutes(30), Suspended(provider, health));
        }

        health.ProbeStartedAtUtc = now;
        health.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);
        return (true, null, null);
    }

    private static string Suspended(string provider, ProviderHealth health) =>
        $"Envios pelo {provider} suspensos depois de {health.ConsecutiveFailures} falhas seguidas (disjuntor). Última: {health.LastError}";

    /// <summary>Resultado de um envio para o disjuntor. Só falhas do provedor contam; erro de conteúdo não.</summary>
    public async Task RecordSendAsync(string provider, Platform platform, Guid publicationId, ErrorCategory category, PublishOutcomeKind kind, string? error, ProviderSettings settings, CancellationToken ct)
    {
        var success = kind is PublishOutcomeKind.Published or PublishOutcomeKind.Processing or PublishOutcomeKind.ProviderQueued or PublishOutcomeKind.ManualRequired;
        var providerFailure = !success && category is ErrorCategory.Transient or ErrorCategory.ProviderUnavailable or ErrorCategory.Unknown or ErrorCategory.MediaRejected;
        if (!success && !providerFailure) return;

        await using var db = await factory.CreateDbContextAsync(ct);
        var now = Now;
        var health = await db.ProviderHealth.FirstOrDefaultAsync(h => h.Provider == provider, ct);
        if (health is null)
        {
            health = new ProviderHealth { Provider = provider };
            db.ProviderHealth.Add(health);
        }

        health.UpdatedAtUtc = now;
        health.ProbeStartedAtUtc = null;
        if (success)
        {
            if (health.Circuit != CircuitState.Closed)
            {
                AddEvent(db, PublishingEventKind.CircuitClosed, platform, provider, null, "Envio de teste bem-sucedido.");
                await AlertAsync(db, $"breaker-closed:{provider}:{health.OpenedAtUtc:yyyyMMddHHmm}",
                    $"✅ {provider}: envios retomados (o envio de teste funcionou).", ct);
            }

            health.Circuit = CircuitState.Closed;
            health.ConsecutiveFailures = 0;
            health.LastFailedPublicationId = null;
            health.OpenUntilUtc = null;
            health.LastSuccessAtUtc = now;
        }
        else
        {
            // A mesma publicação falhando de novo não conta outra vez (a política de tentativas cuida dela),
            // exceto no envio de teste da meia-abertura.
            if (health.LastFailedPublicationId == publicationId && health.Circuit != CircuitState.HalfOpen)
            {
                health.LastError = Trim(error);
                health.LastFailureAtUtc = now;
                await db.SaveChangesAsync(ct);
                return;
            }

            health.LastFailedPublicationId = publicationId;
            health.ConsecutiveFailures++;
            health.LastError = Trim(error);
            health.LastFailureAtUtc = now;
            var reopen = health.Circuit == CircuitState.HalfOpen;
            if (reopen || (health.Circuit == CircuitState.Closed && health.ConsecutiveFailures >= settings.BreakerFailureThreshold))
            {
                health.Circuit = CircuitState.Open;
                health.OpenedAtUtc = now;
                health.OpenUntilUtc = now + TimeSpan.FromMinutes(settings.BreakerCooldownMinutes);
                AddEvent(db, PublishingEventKind.CircuitOpened, platform, provider, null, health.LastError);
                await AlertAsync(db, $"breaker-open:{provider}:{now:yyyyMMddHHmm}",
                    $"⛔ {provider}: envios suspensos por {settings.BreakerCooldownMinutes} min depois de {health.ConsecutiveFailures} falhas seguidas.\n" +
                    $"Última falha: {health.LastError}\nDepois da pausa sai um único envio de teste. Nada é enviado por outro provedor sozinho.", ct);
            }
        }

        // Instagram: aumento de falhas nas últimas 24 h (um aviso por provedor por dia).
        if (!success && platform == Platform.Instagram)
        {
            var since = now - TimeSpan.FromHours(24);
            var recent = await db.PublicationAttempts.AsNoTracking()
                .Where(a => a.StartedAtUtc >= since && a.FinishedAtUtc != null && a.Provider == provider)
                .Join(db.Publications.Where(p => p.Platform == Platform.Instagram && !p.Simulated), a => a.PublicationId, p => p.Id, (a, p) => a.ResultState)
                .ToListAsync(ct);
            var failures = recent.Count(s => s is PublicationState.Failed or PublicationState.RetryWait or PublicationState.Unknown);
            if (failures >= 2 && failures * 10 >= recent.Count * 4)
            {
                await AlertAsync(db, $"ig-failures:{provider}:{now:yyyyMMdd}", ProviderAlerts.InstagramFailuresRising(failures, recent.Count, provider), ct);
            }
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>Validação manual ("testar conexão") do provedor.</summary>
    public async Task RecordValidationAsync(string provider, string? error, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var health = await db.ProviderHealth.FirstOrDefaultAsync(h => h.Provider == provider, ct);
        if (health is null)
        {
            health = new ProviderHealth { Provider = provider };
            db.ProviderHealth.Add(health);
        }

        health.UpdatedAtUtc = Now;
        health.LastValidationError = Trim(error);
        if (error is null) health.LastValidatedAtUtc = Now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Volta o disjuntor ao normal (botão no painel).</summary>
    public async Task ResetBreakerAsync(string provider, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var health = await db.ProviderHealth.FirstOrDefaultAsync(h => h.Provider == provider, ct);
        if (health is null) return;
        health.Circuit = CircuitState.Closed;
        health.ConsecutiveFailures = 0;
        health.OpenUntilUtc = null;
        health.ProbeStartedAtUtc = null;
        health.UpdatedAtUtc = Now;
        AddEvent(db, PublishingEventKind.CircuitClosed, null, provider, null, "Retomado pelo usuário.");
        await db.SaveChangesAsync(ct);
    }

    public void AddEvent(BastDbContext db, PublishingEventKind kind, Platform? platform, string? provider, Guid? publicationId, string? detail) =>
        db.PublishingEvents.Add(new PublishingEvent
        {
            Id = Guid.NewGuid(),
            AtUtc = Now,
            Kind = kind,
            Platform = platform,
            Provider = provider,
            PublicationId = publicationId,
            Detail = Trim(detail),
        });

    /// <summary>
    /// Alerta crítico pelo Telegram, uma única vez por fato (a chave). Alertas do mesmo ciclo são juntados numa só
    /// mensagem pelo <see cref="FlushAlertsAsync"/>, para não virar spam.
    /// </summary>
    public async Task AlertAsync(BastDbContext db, string factKey, string text, CancellationToken ct)
    {
        factKey = factKey.Length > 200 ? factKey[..200] : factKey;
        if (db.PublishingEvents.Local.Any(e => e.Kind == PublishingEventKind.AlertRaised && e.Detail == factKey)) return;
        if (await db.PublishingEvents.AnyAsync(e => e.Kind == PublishingEventKind.AlertRaised && e.Detail == factKey, ct)) return;
        AddEvent(db, PublishingEventKind.AlertRaised, null, null, null, factKey);
        lock (_pending) _pending.Add(text);
    }

    private readonly List<string> _pending = [];

    /// <summary>Alerta disparado fora do motor (ex.: conexão do Buffer): grava o fato e vai junto no próximo lote.</summary>
    public async Task RaiseAlertAsync(string factKey, string text, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await AlertAsync(db, factKey, text, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Grava os alertas acumulados como uma única notificação (chamado no fim de cada ciclo do motor).</summary>
    public async Task FlushAlertsAsync(CancellationToken ct)
    {
        List<string> lines;
        lock (_pending)
        {
            if (_pending.Count == 0) return;
            lines = [.. _pending];
            _pending.Clear();
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        var text = lines.Count == 1 ? lines[0] : $"🚨 {lines.Count} alertas do envio:\n\n" + string.Join("\n\n", lines);
        await NotificationOutbox.AddAsync(db, NotificationKind.ProviderAlert, null, text, Now, ct);
        await db.SaveChangesAsync(ct);
    }

    private static string? Trim(string? text) => text is null ? null : text.Length > 480 ? text[..480] + "…" : text;
}
