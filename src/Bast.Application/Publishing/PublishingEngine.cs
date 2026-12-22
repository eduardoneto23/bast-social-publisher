using Bast.Application.Persistence;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Bast.Application.Publishing;

/// <summary>
/// Executa a fila de publicações. Cada publicação (vídeo x plataforma) é independente:
/// o resultado de uma rede nunca desfaz nem repete o de outra.
/// Toda mudança de estado é gravada antes da chamada à plataforma e confirmada depois dela.
/// </summary>
/// <remarks>
/// Regras contra publicação duplicada:
/// <list type="bullet">
/// <item>Um único ciclo por vez neste processo (trava) e, por publicação, uma reserva (lease) gravada junto com a
/// passagem para UPLOADING, com controle de concorrência: dois ciclos nunca enviam a mesma publicação.</item>
/// <item>O provedor (Meta, Buffer, Telegram...) é gravado na primeira tentativa e mantido. Só troca se a publicação
/// voltou a AGENDADA e o provedor anterior comprovadamente não aceitou o envio.</item>
/// <item>Envio já aceito pelo provedor (<see cref="ISubmissionTracking"/>): o motor só consulta, nunca reenvia.</item>
/// <item>Timeout, queda ou resposta incerta = UNKNOWN: só a consulta ao provedor decide. Sem resposta segura dentro do
/// limite de reconciliação, a publicação é bloqueada (NEEDS_RECONCILIATION) e o usuário é avisado.</item>
/// </list>
/// </remarks>
public sealed class PublishingEngine(
    IDbContextFactory<BastDbContext> factory,
    IConnectorRegistry registry,
    SchedulingService scheduling,
    FolderSync folders,
    Workspace workspace,
    TimeProvider time,
    ILogger<PublishingEngine> logger,
    ProviderReliability? reliability = null)
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ProcessingInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan QueuedInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ManualInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BlockedInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan NotConnectedInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OfflineInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(30);

    private readonly ProviderReliability _reliability = reliability ?? new ProviderReliability(factory, time, new ProviderRouting());
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private readonly string _owner = $"{Environment.ProcessId}:{Guid.NewGuid():N}";

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Espera entre tentativas: 1, 2, 4, 8... minutos, no máximo 1 hora (política padrão).</summary>
    public static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Clamp(attempt - 1, 0, 10))));

    /// <summary>
    /// Na inicialização: um envio que estava em andamento quando o serviço parou tem resultado incerto.
    /// Vai para UNKNOWN e só sai de lá depois de consultar a plataforma. Reservas antigas são liberadas.
    /// </summary>
    public async Task RecoverAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = Now;
        var interrupted = await db.Publications.Include(p => p.Video)
            .Where(p => p.State == PublicationState.Uploading).ToListAsync(ct);

        foreach (var publication in interrupted)
        {
            publication.LastError = "O serviço foi interrompido durante o envio; o resultado não pôde ser confirmado.";
            publication.NextRetryAtUtc = null;
            publication.ErrorCategory = nameof(ErrorCategory.Unknown);
            publication.UncertainSinceUtc ??= now;
            publication.TransitionTo(PublicationState.Unknown, now);
            await NotifyUnknownAsync(db, publication.Video!, publication, ct);
            logger.LogWarning("{Folder} em {Platform}: envio interrompido, resultado incerto. Será reconciliado com a plataforma.",
                publication.Video!.FolderName, publication.Platform);
        }

        var leased = await db.Publications.Where(p => p.LeaseOwner != null).ToListAsync(ct);
        foreach (var publication in leased)
        {
            publication.LeaseOwner = null;
            publication.LeaseExpiresAtUtc = null;
        }

        var openAttempts = await db.PublicationAttempts.Where(a => a.FinishedAtUtc == null).ToListAsync(ct);
        foreach (var attempt in openAttempts)
        {
            attempt.FinishedAtUtc = now;
            attempt.ResultState = PublicationState.Unknown;
            attempt.ErrorCode = nameof(ErrorCategory.Unknown);
            attempt.ErrorMessage = "Serviço interrompido durante a tentativa.";
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task RunCycleAsync(CancellationToken ct)
    {
        // Um ciclo por vez: um segundo pedido (ex.: botão no painel durante o ciclo do serviço) não roda em paralelo.
        if (!await _cycleGate.WaitAsync(0, ct))
        {
            logger.LogDebug("Ciclo do motor ignorado: outro ciclo ainda está em andamento.");
            return;
        }

        try
        {
            var providerSettings = await _reliability.LoadSettingsAsync(ct);
            var settings = await scheduling.GetSettingsAsync(ct);
            if (!settings.Paused)
            {
                await scheduling.ScheduleNewAsync(ct);
                await scheduling.ReflowMissedAsync(ct);
            }

            // Rede desmarcada na Agenda não recebe mais nada, nem o que já estava agendado;
            // rede marcada de novo volta para os vídeos que ainda não começaram a sair.
            await CancelDisabledPlatformsAsync(settings, ct);
            await RestoreEnabledPlatformsAsync(settings, ct);

            // Consultas não publicam nada, então continuam mesmo com a fila pausada.
            await ConfirmPendingAsync(settings, providerSettings, ct);

            if (!settings.Paused)
            {
                await PublishDueAsync(settings, providerSettings, ct);
            }

            await AggregateAsync(settings, ct);
            await folders.SyncAsync(ct);
        }
        finally
        {
            try
            {
                await _reliability.FlushAlertsAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Falha ao gravar alertas do envio ({Type}).", ex.GetType().Name);
            }

            _cycleGate.Release();
        }
    }

    /// <summary>
    /// Cancela as publicações que ainda não começaram (agendadas ou aguardando nova tentativa) das redes
    /// desmarcadas na Agenda. Vale para os verticais; os horizontais vão sempre só para o YouTube.
    /// Envios já em andamento não são mexidos.
    /// </summary>
    private async Task CancelDisabledPlatformsAsync(ScheduleSettings settings, CancellationToken ct)
    {
        var disabled = Enum.GetValues<Platform>().Where(p => !settings.IsPlatformEnabled(p)).ToList();
        if (disabled.Count == 0) return;

        await using var db = await factory.CreateDbContextAsync(ct);
        var stale = await db.Publications.Include(p => p.Video)
            .Where(p => disabled.Contains(p.Platform)
                        && (p.State == PublicationState.Scheduled || p.State == PublicationState.RetryWait)
                        && p.Video!.Lane == VideoLane.Standard)
            .ToListAsync(ct);
        if (stale.Count == 0) return;

        var now = Now;
        foreach (var publication in stale)
        {
            publication.LastError = DisabledReason;
            publication.NextRetryAtUtc = null;
            publication.TransitionTo(PublicationState.Cancelled, now);
            logger.LogInformation("{Folder}: publicação em {Platform} cancelada (rede desmarcada na Agenda).", publication.Video!.FolderName, publication.Platform);
        }

        await db.SaveChangesAsync(ct);
    }

    private const string DisabledReason = "Cancelada: a rede foi desmarcada na Agenda.";

    /// <summary>
    /// Rede marcada de novo na Agenda: os verticais que ainda não começaram a sair (vídeo pronto e com
    /// publicação agendada) voltam a recebê-la no mesmo horário. A publicação cancelada pela Agenda é
    /// reagendada; a que nunca existiu é criada, validando a legenda.
    /// </summary>
    private async Task RestoreEnabledPlatformsAsync(ScheduleSettings settings, CancellationToken ct)
    {
        var active = scheduling.PlatformsFor(VideoLane.Standard, settings);
        if (active.Count == 0) return;

        await using var db = await factory.CreateDbContextAsync(ct);
        var videos = await db.Videos.Include(v => v.Publications)
            .Where(v => v.State == VideoState.Ready && v.Lane == VideoLane.Standard && v.ScheduledAtUtc != null
                        && v.Publications.Any(p => p.State == PublicationState.Scheduled))
            .ToListAsync(ct);

        var now = Now;
        var changed = false;
        foreach (var video in videos)
        {
            foreach (var platform in active)
            {
                var existing = video.Publications.FirstOrDefault(p => p.Platform == platform);
                if (existing is null)
                {
                    scheduling.AddPublication(db, video, platform, video.ScheduledAtUtc, now);
                }
                else if (existing.State == PublicationState.Cancelled && existing.LastError == DisabledReason)
                {
                    existing.LastError = null;
                    existing.ScheduledAtUtc = video.ScheduledAtUtc;
                    existing.TransitionTo(PublicationState.Scheduled, now);
                }
                else
                {
                    continue;
                }

                changed = true;
                logger.LogInformation("{Folder}: {Platform} marcada de novo na Agenda, entra no horário do vídeo.", video.FolderName, platform);
            }
        }

        if (changed) await db.SaveChangesAsync(ct);
    }

    private async Task PublishDueAsync(ScheduleSettings settings, ProviderSettings providerSettings, CancellationToken ct)
    {
        var now = Now;
        List<Guid> due;
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            due = await db.Publications
                .Where(p => (p.State == PublicationState.Scheduled && p.ScheduledAtUtc <= now && (p.NextRetryAtUtc == null || p.NextRetryAtUtc <= now))
                            || (p.State == PublicationState.RetryWait && p.NextRetryAtUtc <= now))
                .OrderBy(p => p.ScheduledAtUtc)
                .Select(p => p.Id)
                .ToListAsync(ct);
        }

        foreach (var id in due)
        {
            ct.ThrowIfCancellationRequested();
            await ExecuteAsync(id, settings, providerSettings, ct);
        }
    }

    /// <summary>Provedor de uma publicação que ainda não começou ou que vai tentar de novo.</summary>
    private string ResolveProvider(BastDbContext db, Publication publication)
    {
        var routed = registry.RoutedProvider(publication.Platform);
        // Registro anterior ao roteamento que já teve tentativa: continua no provedor histórico da rede.
        var recorded = publication.Provider ?? (publication.AttemptCount > 0 || publication.SubmittedAtUtc is not null
            ? ProviderNames.DefaultFor(publication.Platform)
            : null);
        if (recorded is null || recorded == routed) return routed;
        if (registry.SimulationMode) return routed;
        if (publication.ProviderPinned) return recorded;

        // Trocar de provedor só quando o anterior comprovadamente não aceitou nada: publicação voltou a AGENDADA
        // (nova tentativa pedida pelo usuário ou rede remarcada) e sem envio aceito.
        // Envio aceito que terminou em erro definitivo sem nada publicado (ex.: post do Buffer em "error") não prende
        // a publicação ao provedor antigo: a nova tentativa vai pelo provedor escolhido agora.
        var previous = registry.Get(publication.Platform, recorded);
        var tracking = previous as ISubmissionTracking;
        var endedEmpty = tracking?.EndedWithoutPublishing(publication.ExternalId) == true;
        var previousHasIt = (publication.SubmittedAtUtc is not null && !endedEmpty)
                            || tracking?.IsSubmitted(publication.ExternalId) == true;
        if (publication.State != PublicationState.Scheduled || previousHasIt) return recorded;

        _reliability.AddEvent(db, PublishingEventKind.ProviderSwitched, publication.Platform, routed, publication.Id,
            $"{recorded} -> {routed} (o anterior não tinha envio aceito).");
        logger.LogInformation("{Platform}: publicação {Id} passa de {From} para {To}.", publication.Platform, publication.Id, recorded, routed);
        publication.ExternalId = null;
        publication.ProviderStatus = null;
        publication.SubmittedAtUtc = null;
        return routed;
    }

    private async Task ExecuteAsync(Guid publicationId, ScheduleSettings settings, ProviderSettings providerSettings, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var publication = await db.Publications.Include(p => p.Video).FirstAsync(p => p.Id == publicationId, ct);
        if (publication.State is not (PublicationState.Scheduled or PublicationState.RetryWait)) return;

        var now = Now;
        // Reservada por outra execução que ainda está dentro do prazo: não mexe.
        if (publication.LeaseOwner is not null && publication.LeaseOwner != _owner && publication.LeaseExpiresAtUtc > now) return;

        var video = publication.Video!;
        if (video.State == VideoState.Ready)
        {
            video.State = VideoState.Publishing;
            video.UpdatedAtUtc = now;
        }

        var provider = ResolveProvider(db, publication);
        var connector = registry.Get(publication.Platform, provider);
        if (connector is null)
        {
            publication.LastError = provider == ProviderNames.DefaultFor(publication.Platform)
                ? "Rede não conectada; aguardando conexão."
                : $"{provider} não está conectado para {publication.Platform}; aguardando conexão (nada é enviado por outro provedor).";
            publication.NextRetryAtUtc = now + NotConnectedInterval;
            await SaveIgnoringConflictAsync(db, ct);
            return;
        }

        var videoPath = Path.Combine(workspace.ToAbsolute(video.RelativePath), video.VideoFileName);
        if (!File.Exists(videoPath))
        {
            publication.LastError = $"Arquivo de vídeo não encontrado: {videoPath}";
            if (publication.State == PublicationState.Scheduled) publication.TransitionTo(PublicationState.Validating, now);
            publication.TransitionTo(PublicationState.Failed, now);
            await SaveIgnoringConflictAsync(db, ct);
            logger.LogError("{Folder} em {Platform}: {Error}", video.FolderName, publication.Platform, publication.LastError);
            return;
        }

        // Disjuntor do provedor: suspenso = espera, sem gastar tentativa e sem tentar outro provedor.
        var (allowed, retryAt, reason) = await _reliability.TryAcquireSendAsync(provider, ct);
        if (!allowed)
        {
            publication.LastError = reason;
            publication.ErrorCategory = nameof(ErrorCategory.ProviderUnavailable);
            publication.NextRetryAtUtc = retryAt ?? now + NotConnectedInterval;
            await SaveIgnoringConflictAsync(db, ct);
            return;
        }

        // Envio já aceito pelo provedor (ex.: post criado no Buffer): nunca envia de novo, só consulta.
        var alreadySubmitted = connector is ISubmissionTracking tracker && tracker.IsSubmitted(publication.ExternalId);

        publication.TransitionTo(PublicationState.Uploading, now);
        publication.Provider = provider;
        if (!alreadySubmitted) publication.AttemptCount++;
        publication.StartedAtUtc ??= now;
        publication.NextRetryAtUtc = null;
        publication.Simulated = connector.IsSimulation;
        publication.LeaseOwner = _owner;
        publication.LeaseExpiresAtUtc = now + LeaseDuration;
        var attempt = new PublicationAttempt
        {
            Id = Guid.NewGuid(),
            PublicationId = publication.Id,
            Number = await db.PublicationAttempts.CountAsync(a => a.PublicationId == publication.Id, ct) + 1,
            StartedAtUtc = now,
            Provider = provider,
        };
        db.PublicationAttempts.Add(attempt);
        if (alreadySubmitted)
        {
            _reliability.AddEvent(db, PublishingEventKind.DuplicatePrevented, publication.Platform, provider, publication.Id,
                "Envio já aceito pelo provedor: consulta em vez de reenviar.");
            await _reliability.AlertAsync(db, $"dup:{publication.Id}",
                $"🛡️ Possível duplicidade evitada: {video.FolderName} em {publication.Platform} ({provider}).\n" +
                "Uma nova tentativa foi pedida, mas o provedor já tinha aceitado o envio: o sistema só consulta, sem reenviar.", ct);
        }

        // Gravado antes de falar com a plataforma: se o serviço cair agora, a reinicialização
        // encontra UPLOADING e trata como resultado incerto, em vez de enviar de novo.
        // Conflito de versão = outra execução reservou primeiro: esta desiste sem enviar.
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogWarning("{Folder} em {Platform}: outra execução já reservou esta publicação; nada foi enviado aqui.",
                video.FolderName, publication.Platform);
            return;
        }

        PublishOutcome outcome;
        try
        {
            var request = await BuildRequestAsync(db, publication, video, videoPath, ct);
            outcome = alreadySubmitted ? await connector.CheckAsync(request, ct) : await connector.PublishAsync(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Erro inesperado (inclusive timeout) não prova que a publicação falhou.
            outcome = PublishOutcome.Unknown($"Erro inesperado durante o envio: {ex.Message}");
        }

        var category = await ApplyAsync(db, video, publication, attempt, outcome, settings, providerSettings, fromCheck: alreadySubmitted, ct);
        publication.LeaseOwner = null;
        publication.LeaseExpiresAtUtc = null;
        if (publication.State == PublicationState.Unknown) await NotifyUnknownAsync(db, video, publication, ct);
        await db.SaveChangesAsync(ct);
        if (!alreadySubmitted)
        {
            await _reliability.RecordSendAsync(provider, publication.Platform, publication.Id, category, outcome.Kind, outcome.Error, providerSettings, ct);
        }

        Log(video, publication);
    }

    private async Task SaveIgnoringConflictAsync(BastDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Outra execução mexeu na publicação ao mesmo tempo; a dela vale.
        }
    }

    private Task NotifyUnknownAsync(BastDbContext db, Video video, Publication publication, CancellationToken ct) =>
        NotificationOutbox.AddAsync(db, NotificationKind.PublicationUnknown, $"publication:{publication.Id}:unknown",
            NotificationOutbox.PublicationUnknown(video, publication), Now, ct);

    /// <summary>Consulta os provedores sobre publicações em processamento, na fila do provedor ou de resultado incerto.</summary>
    private async Task ConfirmPendingAsync(ScheduleSettings settings, ProviderSettings providerSettings, CancellationToken ct)
    {
        var now = Now;
        List<Guid> pending;
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            pending = await db.Publications
                .Where(p => (p.State == PublicationState.Unknown || p.State == PublicationState.Processing
                             || p.State == PublicationState.ProviderQueued || p.State == PublicationState.ManualRequired
                             || p.State == PublicationState.NeedsReconciliation)
                            && (p.NextRetryAtUtc == null || p.NextRetryAtUtc <= now))
                .Select(p => p.Id)
                .ToListAsync(ct);
        }

        foreach (var id in pending)
        {
            ct.ThrowIfCancellationRequested();
            await using var db = await factory.CreateDbContextAsync(ct);
            var publication = await db.Publications.Include(p => p.Video).FirstAsync(p => p.Id == id, ct);
            // Bloqueada só é consultada de hora em hora (nunca gera envio; só pode confirmar que saiu).
            if (publication.State == PublicationState.NeedsReconciliation && publication.NextRetryAtUtc is null) continue;

            var provider = publication.Provider ?? ProviderNames.DefaultFor(publication.Platform);
            var connector = registry.Get(publication.Platform, provider);
            if (connector is null) continue;

            var video = publication.Video!;
            var videoPath = Path.Combine(workspace.ToAbsolute(video.RelativePath), video.VideoFileName);

            PublishOutcome outcome;
            try
            {
                outcome = await connector.CheckAsync(await BuildRequestAsync(db, publication, video, videoPath, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                outcome = PublishOutcome.Unknown($"Não foi possível consultar a plataforma: {ex.Message}") with { Category = ErrorCategory.Monitoring };
            }

            await ApplyAsync(db, video, publication, null, outcome, settings, providerSettings, fromCheck: true, ct);
            await SaveIgnoringConflictAsync(db, ct);
            Log(video, publication);
        }
    }

    /// <summary>Intervalo das consultas de um resultado incerto: 1 min no começo, espaçando para poupar o limite da API.</summary>
    private static TimeSpan UnknownInterval(int checks) =>
        checks < 10 ? CheckInterval : checks < 30 ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(15);

    private async Task<ErrorCategory> ApplyAsync(BastDbContext db, Video video, Publication publication, PublicationAttempt? attempt, PublishOutcome outcome,
        ScheduleSettings settings, ProviderSettings providerSettings, bool fromCheck, CancellationToken ct)
    {
        var now = Now;
        var provider = publication.Provider ?? ProviderNames.DefaultFor(publication.Platform);
        if (outcome.ExternalId is not null) publication.ExternalId = outcome.ExternalId;
        if (outcome.Url is not null) publication.ExternalUrl = outcome.Url;
        if (outcome.Warning is not null) publication.Warning = outcome.Warning;
        if (outcome.ProviderStatus is not null) publication.ProviderStatus = outcome.ProviderStatus;

        var category = ErrorClassifier.Classify(outcome);
        var kind = outcome.Kind;
        // Só uma consulta pode afirmar que a plataforma não tem a publicação.
        if (kind == PublishOutcomeKind.NotFound && !fromCheck) kind = PublishOutcomeKind.Transient;
        // Falha temporária ao consultar não diz nada sobre a publicação: continua aguardando confirmação.
        if (kind is PublishOutcomeKind.Transient or PublishOutcomeKind.AuthRequired or PublishOutcomeKind.Offline or PublishOutcomeKind.Waiting && fromCheck)
        {
            kind = PublishOutcomeKind.Unknown;
            category = ErrorCategory.Monitoring;
        }

        // O provedor já tinha aceitado (ou a publicação está bloqueada) e agora diz que não tem: pode ter saído e sido
        // apagado. Nunca vira reenvio automático.
        if (kind == PublishOutcomeKind.NotFound
            && publication.State is PublicationState.ProviderQueued or PublicationState.ManualRequired or PublicationState.NeedsReconciliation)
        {
            kind = PublishOutcomeKind.ReconciliationRequired;
            outcome = outcome with { Error = $"O provedor não encontra mais o envio que tinha aceitado ({outcome.Error ?? "sem detalhe"}). Confira a rede; reenvio bloqueado." };
        }

        if (category == ErrorCategory.Monitoring && fromCheck)
        {
            // Falha de monitoramento: registrada à parte (não é falha de publicação), no máximo uma vez a cada 30 min.
            var since = now - TimeSpan.FromMinutes(30);
            if (!await db.PublishingEvents.AnyAsync(e => e.Kind == PublishingEventKind.MonitoringFailed && e.PublicationId == publication.Id && e.AtUtc > since, ct))
            {
                _reliability.AddEvent(db, PublishingEventKind.MonitoringFailed, publication.Platform, provider, publication.Id, outcome.Error);
            }
        }

        var previousState = publication.State;
        switch (kind)
        {
            case PublishOutcomeKind.Published:
                publication.LastError = null;
                publication.NextRetryAtUtc = null;
                publication.SubmittedAtUtc ??= now;
                publication.TransitionTo(PublicationState.Published, now);
                break;

            case PublishOutcomeKind.Processing:
                if (publication.State != PublicationState.Processing) publication.TransitionTo(PublicationState.Processing, now);
                publication.NextRetryAtUtc = now + (outcome.RetryAfter ?? ProcessingInterval);
                break;

            case PublishOutcomeKind.ProviderQueued:
                if (publication.State != PublicationState.ProviderQueued) publication.TransitionTo(PublicationState.ProviderQueued, now);
                if (publication.SubmittedAtUtc is null)
                {
                    publication.SubmittedAtUtc = now;
                    _reliability.AddEvent(db, PublishingEventKind.ProviderAccepted, publication.Platform, provider, publication.Id, outcome.ProviderStatus);
                }

                publication.UncertainSinceUtc ??= now;
                publication.LastError = null;
                publication.NextRetryAtUtc = now + (outcome.RetryAfter ?? QueuedInterval);
                break;

            case PublishOutcomeKind.ManualRequired:
                if (publication.State != PublicationState.ManualRequired)
                {
                    publication.TransitionTo(PublicationState.ManualRequired, now);
                    _reliability.AddEvent(db, PublishingEventKind.ManualActionRequired, publication.Platform, provider, publication.Id, outcome.Error);
                    await _reliability.AlertAsync(db, $"manual:{publication.Id}",
                        ProviderAlerts.ManualRequired(video, publication, outcome.Error), ct);
                }

                publication.LastError = outcome.Error;
                publication.NextRetryAtUtc = now + (outcome.RetryAfter ?? ManualInterval);
                break;

            case PublishOutcomeKind.ReconciliationRequired:
                await BlockAsync(db, video, publication, outcome.Error ?? "Resultado incerto: reenvio bloqueado.", provider, ct);
                break;

            case PublishOutcomeKind.Permanent:
                publication.LastError = outcome.Error ?? "Falha definitiva informada pela plataforma.";
                publication.NextRetryAtUtc = null;
                publication.TransitionTo(PublicationState.Failed, now);
                if (provider == ProviderNames.Buffer)
                {
                    await _reliability.AlertAsync(db, $"failed:{publication.Id}", ProviderAlerts.PermanentFailure(video, publication), ct);
                }

                break;

            case PublishOutcomeKind.Transient or PublishOutcomeKind.NotFound:
            {
                var decision = RetryPolicy.Decide(category, publication.AttemptCount, settings.MaxAttempts, outcome.RetryAfter, publication.Id, providerSettings);
                publication.LastError = outcome.Error ?? "Falha temporária.";
                if (!decision.Retry)
                {
                    publication.LastError += " " + decision.StopReason;
                    publication.NextRetryAtUtc = null;
                    publication.TransitionTo(PublicationState.Failed, now);
                    if (provider == ProviderNames.Buffer)
                    {
                        await _reliability.AlertAsync(db, $"failed:{publication.Id}", ProviderAlerts.PermanentFailure(video, publication), ct);
                    }
                }
                else
                {
                    if (!decision.CountsAttempt) publication.AttemptCount = Math.Max(0, publication.AttemptCount - 1);
                    publication.NextRetryAtUtc = now + decision.Delay;
                    publication.TransitionTo(PublicationState.RetryWait, now);
                }

                break;
            }

            case PublishOutcomeKind.AuthRequired or PublishOutcomeKind.Offline or PublishOutcomeKind.Waiting:
                // Condição externa (conta desconectada, internet fora, outra rede ainda publicando): espera sem gastar tentativa.
                publication.LastError = outcome.Error ?? "Aguardando conexão.";
                publication.AttemptCount = Math.Max(0, publication.AttemptCount - 1);
                publication.NextRetryAtUtc = now + (outcome.RetryAfter ?? (kind == PublishOutcomeKind.Offline ? OfflineInterval : NotConnectedInterval));
                publication.TransitionTo(PublicationState.RetryWait, now);
                break;

            case PublishOutcomeKind.Skipped:
                publication.LastError = outcome.Error ?? "Publicação dispensada.";
                publication.NextRetryAtUtc = null;
                if (publication.State == PublicationState.Uploading) publication.TransitionTo(PublicationState.Processing, now);
                if (PublicationStateMachine.CanTransition(publication.State, PublicationState.Cancelled))
                {
                    publication.TransitionTo(PublicationState.Cancelled, now);
                }
                else
                {
                    await BlockAsync(db, video, publication, "Dispensada pelo usuário, mas o provedor já tinha aceitado o envio. Confira a rede.", provider, ct);
                }

                break;

            case PublishOutcomeKind.Unknown:
                publication.LastError = outcome.Error ?? "Resultado não confirmado.";
                if (publication.State == PublicationState.Uploading) publication.TransitionTo(PublicationState.Unknown, now);
                if (publication.State == PublicationState.Unknown) publication.UncertainSinceUtc ??= now;
                publication.NextRetryAtUtc = publication.State == PublicationState.NeedsReconciliation
                    ? now + BlockedInterval
                    : now + (outcome.RetryAfter ?? UnknownInterval(publication.ReconcileChecks));
                break;
        }

        // Saiu do estado incerto por uma resposta do provedor (achou o envio, confirmou, ou comprovou que não existe).
        if (fromCheck && previousState is PublicationState.Unknown or PublicationState.NeedsReconciliation
                      && publication.State is not (PublicationState.Unknown or PublicationState.NeedsReconciliation))
        {
            _reliability.AddEvent(db, PublishingEventKind.ReconciliationResolved, publication.Platform, provider, publication.Id,
                $"{previousState} -> {publication.State}");
        }

        if (fromCheck)
        {
            publication.LastCheckedAtUtc = now;
            if (publication.State is PublicationState.Unknown or PublicationState.ProviderQueued or PublicationState.NeedsReconciliation or PublicationState.ManualRequired)
            {
                publication.ReconcileChecks++;
            }
        }

        // Estado final ou falha comprovada (vai tentar de novo do zero): o relógio da reconciliação recomeça.
        if (PublicationStateMachine.IsTerminal(publication.State) || publication.State == PublicationState.RetryWait)
        {
            publication.UncertainSinceUtc = null;
            publication.ReconcileChecks = 0;
        }

        await EnforceReconciliationLimitAsync(db, video, publication, providerSettings, provider, ct);

        var stored = category == ErrorCategory.None ? null : category.ToString();
        publication.ErrorCategory = stored;

        if (attempt is not null)
        {
            attempt.FinishedAtUtc = now;
            attempt.ResultState = publication.State;
            attempt.ErrorMessage = outcome.Error;
            attempt.ErrorCode = stored;
        }

        return category;
    }

    /// <summary>
    /// Limite da reconciliação: resultado incerto por consultas demais (ou tempo demais) é bloqueado e avisado.
    /// Envio parado na fila do provedor além do prazo só gera aviso (o provedor ainda pode publicar) e passa a
    /// ser consultado com menos frequência.
    /// </summary>
    private async Task EnforceReconciliationLimitAsync(BastDbContext db, Video video, Publication publication, ProviderSettings providerSettings, string provider, CancellationToken ct)
    {
        if (publication.UncertainSinceUtc is not { } since) return;
        var now = Now;
        var overdue = publication.ReconcileChecks >= providerSettings.ReconcileMaxChecks
                      || now - since >= TimeSpan.FromHours(providerSettings.ReconcileMaxHours);
        if (!overdue) return;

        if (publication.State == PublicationState.Unknown)
        {
            await BlockAsync(db, video, publication,
                $"Sem confirmação do {provider} depois de {publication.ReconcileChecks} consultas em {(now - since).TotalHours:0.#} h. " +
                "Reenvio bloqueado: confira a rede e resolva no painel.", provider, ct);
        }
        else if (publication.State == PublicationState.ProviderQueued)
        {
            await _reliability.AlertAsync(db, $"stuck:{publication.Id}", ProviderAlerts.StuckAtProvider(video, publication, provider), ct);
            if (publication.NextRetryAtUtc < now + TimeSpan.FromMinutes(15)) publication.NextRetryAtUtc = now + TimeSpan.FromMinutes(15);
        }
    }

    private async Task BlockAsync(BastDbContext db, Video video, Publication publication, string reason, string provider, CancellationToken ct)
    {
        var now = Now;
        publication.LastError = reason;
        publication.NextRetryAtUtc = now + BlockedInterval;
        if (publication.State != PublicationState.NeedsReconciliation)
        {
            publication.TransitionTo(PublicationState.NeedsReconciliation, now);
            _reliability.AddEvent(db, PublishingEventKind.ReconciliationBlocked, publication.Platform, provider, publication.Id, reason);
            _reliability.AddEvent(db, PublishingEventKind.RetryBlocked, publication.Platform, provider, publication.Id, reason);
            await _reliability.AlertAsync(db, $"blocked:{publication.Id}", ProviderAlerts.Blocked(video, publication, provider), ct);
        }
    }

    /// <summary>Atualiza a situação do vídeo quando todas as suas publicações chegaram a um estado final.</summary>
    private async Task AggregateAsync(ScheduleSettings settings, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var videos = await db.Videos.Include(v => v.Publications)
            .Where(v => (v.State == VideoState.Ready || v.State == VideoState.Publishing) && v.Publications.Any())
            .ToListAsync(ct);

        var now = Now;
        foreach (var video in videos.Where(v => v.Publications.All(p => PublicationStateMachine.IsTerminal(p.State))))
        {
            // Rede que recusou o vídeo antes de qualquer envio (ex.: longo demais para Reels do Facebook)
            // não é erro do vídeo: ele saiu nas redes que aceitam. Erro é falha durante o envio.
            var published = video.Publications.Any(p => p.State == PublicationState.Published);
            var failedSending = video.Publications.Any(p => p.State == PublicationState.Failed && p.AttemptCount > 0);
            var failedAny = video.Publications.Any(p => p.State == PublicationState.Failed);
            video.State = failedSending || (failedAny && !published) ? VideoState.Error
                : published ? VideoState.Published
                : VideoState.Archived;
            video.UpdatedAtUtc = now;
            // Vertical publicado no automático: espera o envio manual nas outras redes (pasta PENDENTE MANUAL).
            if (video.State == VideoState.Published && video.Lane == VideoLane.Standard && settings.ManualPosting)
            {
                video.ManualPendingSinceUtc ??= now;
            }
            if (NotificationOutbox.VideoFinished(video) is { } summary)
            {
                await NotificationOutbox.AddAsync(db, NotificationKind.VideoFinished, $"video:{video.Id}:finished", summary, now, ct);
            }

            logger.LogInformation("{Folder} finalizado: {State} ({Summary}).", video.FolderName, video.State,
                string.Join(", ", video.Publications.OrderBy(p => p.Platform).Select(p => $"{p.Platform}: {p.State}")));
        }

        await db.SaveChangesAsync(ct);
    }

    private static async Task<PublishRequest> BuildRequestAsync(BastDbContext db, Publication publication, Video video, string videoPath, CancellationToken ct)
    {
        var siblings = await db.Publications.AsNoTracking()
            .Where(p => p.VideoId == publication.VideoId && p.Id != publication.Id)
            .Select(p => new SiblingPublication(p.Platform, p.State, p.ExternalId))
            .ToListAsync(ct);
        var folder = Path.GetDirectoryName(videoPath)!;
        return new PublishRequest(
            publication.Id,
            publication.IdempotencyKey,
            videoPath,
            video.ThumbnailFileName is null ? null : Path.Combine(folder, video.ThumbnailFileName),
            CaptionRules.TextFor(video.CaptionText),
            CaptionRules.YouTubeTitle(video.CaptionText),
            publication.ExternalId,
            async externalId =>
            {
                publication.ExternalId = externalId;
                await db.SaveChangesAsync();
            },
            siblings);
    }

    private void Log(Video video, Publication publication)
    {
        var level = publication.State is PublicationState.Failed or PublicationState.Unknown or PublicationState.NeedsReconciliation ? LogLevel.Warning : LogLevel.Information;
        logger.Log(level, "{Folder} em {Platform} ({Provider}): {State}{Simulated}{Error}", video.FolderName, publication.Platform,
            publication.Provider ?? ProviderNames.DefaultFor(publication.Platform), publication.State,
            publication.Simulated ? " (simulação)" : "", publication.LastError is null ? "" : " - " + publication.LastError);
    }
}
