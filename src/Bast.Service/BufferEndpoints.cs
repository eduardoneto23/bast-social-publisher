using Bast.Application.Persistence;
using Bast.Application.Publishing;
using Bast.Connectors.Buffer;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;

namespace Bast.Service;

/// <summary>
/// API local do painel para o Buffer e os provedores de distribuição. A chave do Buffer entra por aqui e nunca sai:
/// nenhuma resposta a devolve, nem mascarada.
/// </summary>
public static class BufferEndpoints
{
    public static void MapBufferEndpoints(this WebApplication app)
    {
        app.MapGet("/api/buffer/status", async (BufferAuth auth, ProviderReliability reliability, IDbContextFactory<BastDbContext> factory, CancellationToken ct) =>
        {
            var health = await reliability.GetHealthAsync(ProviderNames.Buffer, ct);
            var settings = await reliability.LoadSettingsAsync(ct);
            await using var db = await factory.CreateDbContextAsync(ct);
            var inFlight = await db.Publications.CountAsync(p => p.Provider == ProviderNames.Buffer
                && (p.State == PublicationState.Uploading || p.State == PublicationState.Processing || p.State == PublicationState.ProviderQueued
                    || p.State == PublicationState.Unknown || p.State == PublicationState.ManualRequired || p.State == PublicationState.NeedsReconciliation), ct);
            return Results.Ok(new
            {
                status = auth.Status,
                channels = auth.Status.Channels.Select(c => new
                {
                    c.Id, c.Service, c.Name, c.DisplayName, c.Type, c.IsDisconnected, c.IsLocked, c.IsQueuePaused, c.HasActiveMemberDevice,
                    eligibility = c.Eligibility, problem = c.Problem, supportsAutomatic = c.SupportsAutomatic,
                }),
                health = new
                {
                    health.Circuit, health.ConsecutiveFailures, health.OpenUntilUtc, health.LastError, health.LastFailureAtUtc,
                    health.LastSuccessAtUtc, health.LastValidatedAtUtc, health.LastValidationError,
                },
                routing = new { tiktok = settings.TikTokProvider, instagram = settings.InstagramProvider },
                inFlight,
            });
        });

        app.MapPost("/api/buffer/connect", async (BufferKeyInput input, BufferAuth auth, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.ApiKey)) return Results.BadRequest(new { problems = new[] { "Informe a chave da API do Buffer." } });
            var error = await auth.ConnectAsync(input.ApiKey, ct);
            return error is null ? Results.Ok(new { ok = true, status = auth.Status }) : Results.Ok(new { ok = false, message = error });
        });

        app.MapPost("/api/buffer/test", async (BufferAuth auth, CancellationToken ct) =>
        {
            var error = await auth.RefreshAsync(ct);
            return Results.Ok(new { ok = error is null, message = error ?? "Conexão com o Buffer funcionando.", status = auth.Status });
        });

        app.MapPut("/api/buffer/selection", async (BufferSelectionInput input, BufferAuth auth, CancellationToken ct) =>
        {
            var error = await auth.SelectAsync(input.OrganizationId, input.TikTokChannelId, input.InstagramChannelId, ct);
            return error is null ? Results.Ok(new { ok = true, status = auth.Status }) : Results.BadRequest(new { problems = new[] { error } });
        });

        app.MapDelete("/api/buffer", async (bool? force, BufferAuth auth, ProviderReliability reliability, IDbContextFactory<BastDbContext> factory, CancellationToken ct) =>
        {
            var settings = await reliability.LoadSettingsAsync(ct);
            await using var db = await factory.CreateDbContextAsync(ct);
            var inFlight = await db.Publications.CountAsync(p => p.Provider == ProviderNames.Buffer
                && (p.State == PublicationState.Uploading || p.State == PublicationState.Processing || p.State == PublicationState.ProviderQueued
                    || p.State == PublicationState.Unknown || p.State == PublicationState.ManualRequired), ct);
            if (inFlight > 0 && force != true)
            {
                return Results.Conflict(new { problems = new[] { $"{inFlight} publicação(ões) pelo Buffer ainda sem resultado: sem a conexão elas não podem ser acompanhadas. Desconecte depois, ou confirme." } });
            }

            auth.Disconnect();
            // Rede que usava o Buffer volta ao provedor padrão (nada é reenviado: o que já saiu pelo Buffer continua registrado nele).
            await reliability.SaveSettingsAsync(s =>
            {
                if (s.TikTokProvider == ProviderNames.Buffer) s.TikTokProvider = ProviderNames.Telegram;
                if (s.InstagramProvider == ProviderNames.Buffer) s.InstagramProvider = ProviderNames.Meta;
            }, ct);
            return Results.Ok(new { ok = true, revertedTo = new { tiktok = ProviderNames.Telegram, instagram = ProviderNames.Meta }, previous = new { settings.TikTokProvider, settings.InstagramProvider } });
        });

        app.MapGet("/api/providers/settings", async (ProviderReliability reliability, CancellationToken ct) =>
            Results.Ok(await reliability.LoadSettingsAsync(ct)));

        app.MapPut("/api/providers/settings", async (ProviderSettingsInput input, ProviderReliability reliability, BufferAuth auth, CancellationToken ct) =>
        {
            if ((input.TikTokProvider == ProviderNames.Buffer || input.InstagramProvider == ProviderNames.Buffer) && !auth.IsConnected)
            {
                return Results.BadRequest(new { problems = new[] { "Conecte o Buffer antes de escolhê-lo como provedor." } });
            }

            var problems = await reliability.SaveSettingsAsync(s =>
            {
                if (input.TikTokProvider is { } tiktok) s.TikTokProvider = tiktok;
                if (input.InstagramProvider is { } instagram) s.InstagramProvider = instagram;
                if (input.BufferAutoResendAfterVerifiedAbsence is { } resend) s.BufferAutoResendAfterVerifiedAbsence = resend;
                if (input.BackoffBaseSeconds is { } b) s.BackoffBaseSeconds = b;
                if (input.BackoffMaxMinutes is { } m) s.BackoffMaxMinutes = m;
                if (input.JitterPercent is { } j) s.JitterPercent = j;
                if (input.MediaRejectedMaxAttempts is { } ma) s.MediaRejectedMaxAttempts = ma;
                if (input.MediaRejectedBackoffMinutes is { } mb) s.MediaRejectedBackoffMinutes = mb;
                if (input.BreakerFailureThreshold is { } bt) s.BreakerFailureThreshold = bt;
                if (input.BreakerCooldownMinutes is { } bc) s.BreakerCooldownMinutes = bc;
                if (input.ReconcileMaxChecks is { } rc) s.ReconcileMaxChecks = rc;
                if (input.ReconcileMaxHours is { } rh) s.ReconcileMaxHours = rh;
            }, ct);
            return problems.Count == 0 ? Results.Ok(await reliability.LoadSettingsAsync(ct)) : Results.BadRequest(new { problems });
        });

        app.MapPost("/api/providers/{provider}/reset-breaker", async (string provider, ProviderReliability reliability, CancellationToken ct) =>
        {
            await reliability.ResetBreakerAsync(provider, ct);
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/providers/metrics", async (PublishingMetrics metrics, ProviderReliability reliability, CancellationToken ct) =>
        {
            var all = await metrics.ComputeAsync(null, ct);
            var last7 = await metrics.ComputeAsync(DateTime.UtcNow.AddDays(-7), ct);
            return Results.Ok(new
            {
                all,
                last7,
                instagram = await metrics.CompareInstagramAsync(ct),
                tiktok = all.Where(m => m.Platform == Platform.TikTok),
                health = await reliability.GetAllHealthAsync(ct),
            });
        });

        app.MapPost("/api/publications/{id:guid}/resolve", async (Guid id, ResolveInput input, ReconciliationCommands commands, CancellationToken ct) =>
        {
            ReconciliationCommands.Resolution? resolution = input.Resolution switch
            {
                "published" => ReconciliationCommands.Resolution.Published,
                "not-published" => ReconciliationCommands.Resolution.NotPublished,
                "cancel" => ReconciliationCommands.Resolution.Cancel,
                _ => null,
            };
            if (resolution is null) return Results.BadRequest(new { problems = new[] { "Resolução inválida (published, not-published ou cancel)." } });
            var (ok, message) = await commands.ResolveAsync(id, resolution.Value, input.Url, ct);
            return ok ? Results.Ok(new { ok, message }) : Results.BadRequest(new { problems = new[] { message } });
        });

        app.MapPost("/api/buffer/test-post/preview", async (TestPostInput input, TestPublication test, CancellationToken ct) =>
        {
            if (!Enum.TryParse<Platform>(input.Platform, true, out var platform)) return Results.BadRequest(new { problems = new[] { "Rede inválida." } });
            var (preview, problem) = await test.PreviewAsync(input.VideoId, platform, ProviderNames.Buffer, ct);
            return preview is null ? Results.BadRequest(new { problems = new[] { problem } }) : Results.Ok(preview);
        });

        app.MapPost("/api/buffer/test-post/confirm", async (TestPostConfirmInput input, TestPublication test, CancellationToken ct) =>
        {
            if (!input.Confirm) return Results.BadRequest(new { problems = new[] { "A publicação de teste exige confirmação explícita." } });
            if (!Enum.TryParse<Platform>(input.Platform, true, out var platform)) return Results.BadRequest(new { problems = new[] { "Rede inválida." } });
            var (ok, message) = await test.ConfirmAsync(input.VideoId, platform, input.ConfirmationToken, ct);
            return ok ? Results.Ok(new { ok, message }) : Results.BadRequest(new { problems = new[] { message } });
        });

        // Publicações bloqueadas ou aguardando ação (para o card de monitoramento).
        app.MapGet("/api/providers/attention", async (IDbContextFactory<BastDbContext> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            return Results.Ok(await db.Publications.AsNoTracking().Include(p => p.Video)
                .Where(p => p.State == PublicationState.NeedsReconciliation || p.State == PublicationState.ManualRequired
                            || p.State == PublicationState.Unknown || p.State == PublicationState.ProviderQueued)
                .Select(p => new
                {
                    p.Id, p.VideoId, folder = p.Video!.FolderName, p.Platform, provider = p.Provider, p.State, p.ProviderStatus,
                    p.LastError, p.ErrorCategory, p.SubmittedAtUtc, p.UncertainSinceUtc, p.ReconcileChecks, p.LastCheckedAtUtc,
                })
                .ToListAsync(ct));
        });
    }
}

public sealed record BufferKeyInput(string ApiKey);
public sealed record BufferSelectionInput(string? OrganizationId, string? TikTokChannelId, string? InstagramChannelId);
public sealed record ProviderSettingsInput(
    string? TikTokProvider, string? InstagramProvider, bool? BufferAutoResendAfterVerifiedAbsence,
    int? BackoffBaseSeconds, int? BackoffMaxMinutes, int? JitterPercent, int? MediaRejectedMaxAttempts, int? MediaRejectedBackoffMinutes,
    int? BreakerFailureThreshold, int? BreakerCooldownMinutes, int? ReconcileMaxChecks, int? ReconcileMaxHours);
public sealed record ResolveInput(string Resolution, string? Url);
public sealed record TestPostInput(Guid VideoId, string Platform);
public sealed record TestPostConfirmInput(Guid VideoId, string Platform, string ConfirmationToken, bool Confirm);
