using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Bast.Application.Persistence;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;

namespace Bast.Application.Publishing;

public sealed record TestPublicationPreview(
    Guid VideoId,
    Guid PublicationId,
    Platform Platform,
    string Provider,
    string Folder,
    string Caption,
    DateTime? CurrentScheduleUtc,
    string ConfirmationToken,
    DateTime ExpiresAtUtc);

/// <summary>
/// Publicação de teste por um provedor (ex.: Buffer). Em duas etapas: a prévia mostra rede, vídeo e legenda e devolve um
/// código de confirmação válido por 10 minutos, preso exatamente a esses dados; só a confirmação com esse código antecipa
/// a publicação daquela rede para agora, presa ao provedor escolhido. Quem envia continua sendo o motor, com todas as
/// proteções contra duplicidade. Nenhum outro horário da agenda muda.
/// </summary>
public sealed class TestPublication(IDbContextFactory<BastDbContext> factory, IConnectorRegistry registry, TimeProvider time)
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, (Guid PublicationId, string Provider, string Fingerprint, DateTime Expires)> _tokens = new();

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<(TestPublicationPreview? Preview, string? Problem)> PreviewAsync(Guid videoId, Platform platform, string provider, CancellationToken ct)
    {
        var (publication, video, problem) = await FindAsync(videoId, platform, provider, ct);
        if (problem is not null) return (null, problem);

        var caption = CaptionRules.TextFor(video!.CaptionText);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var expires = Now + TokenLifetime;
        foreach (var stale in _tokens.Where(t => t.Value.Expires < Now).Select(t => t.Key).ToList()) _tokens.TryRemove(stale, out _);
        _tokens[token] = (publication!.Id, provider, Fingerprint(video, platform, caption), expires);
        return (new TestPublicationPreview(video.Id, publication.Id, platform, provider, video.FolderName, caption, publication.ScheduledAtUtc, token, expires), null);
    }

    public async Task<(bool Ok, string Message)> ConfirmAsync(Guid videoId, Platform platform, string token, CancellationToken ct)
    {
        if (!_tokens.TryRemove(token, out var entry) || entry.Expires < Now)
        {
            return (false, "Confirmação inválida ou vencida. Abra a prévia de novo.");
        }

        var (publication, video, problem) = await FindAsync(videoId, platform, entry.Provider, ct);
        if (problem is not null) return (false, problem);
        if (publication!.Id != entry.PublicationId || Fingerprint(video!, platform, CaptionRules.TextFor(video!.CaptionText)) != entry.Fingerprint)
        {
            return (false, "O vídeo, a rede ou a legenda mudaram depois da prévia. Abra a prévia de novo.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        var tracked = await db.Publications.FirstAsync(p => p.Id == publication.Id, ct);
        if (tracked.State != PublicationState.Scheduled || tracked.Version != publication.Version)
        {
            return (false, "A publicação mudou de estado depois da prévia. Nada foi alterado.");
        }

        tracked.Provider = entry.Provider;
        tracked.ProviderPinned = true;
        tracked.ScheduledAtUtc = Now;
        tracked.NextRetryAtUtc = null;
        tracked.UpdatedAtUtc = Now;
        await db.SaveChangesAsync(ct);
        return (true, $"Confirmado: {video.FolderName} sai no {platform} pelo {entry.Provider} no próximo ciclo do motor.");
    }

    private async Task<(Publication? Publication, Video? Video, string? Problem)> FindAsync(Guid videoId, Platform platform, string provider, CancellationToken ct)
    {
        // Nesta fase o teste é só do Buffer, e só para TikTok e Instagram.
        if (provider != ProviderNames.Buffer || platform is not (Platform.TikTok or Platform.Instagram))
        {
            return (null, null, $"O {provider} não atende o {platform}.");
        }

        if (registry.Get(platform, provider) is null)
        {
            return (null, null, $"O {provider} não está conectado para o {platform} (ou o canal não foi escolhido).");
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        var video = await db.Videos.AsNoTracking().Include(v => v.Publications).FirstOrDefaultAsync(v => v.Id == videoId, ct);
        if (video is null) return (null, null, "Vídeo não encontrado.");
        var publication = video.Publications.FirstOrDefault(p => p.Platform == platform);
        if (publication is null)
        {
            return (null, null, $"O vídeo não tem publicação no {platform}. Marque a rede na Agenda antes do teste (a agenda não é alterada aqui).");
        }

        if (publication.State != PublicationState.Scheduled || publication.AttemptCount > 0 || publication.SubmittedAtUtc is not null)
        {
            return (null, null, $"Só uma publicação ainda não enviada pode ser usada no teste (estado atual: {publication.State}).");
        }

        return (publication, video, null);
    }

    private static string Fingerprint(Video video, Platform platform, string caption) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{video.Id}|{video.ContentHash}|{platform}|{caption}")));
}
