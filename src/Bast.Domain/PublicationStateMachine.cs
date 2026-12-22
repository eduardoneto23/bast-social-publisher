using static Bast.Domain.PublicationState;

namespace Bast.Domain;

/// <summary>
/// Transições permitidas entre estados de publicação.
/// Regra central: UNKNOWN nunca volta direto para UPLOADING; só sai por reconciliação
/// (PUBLISHED, PROCESSING, RETRY_WAIT ou FAILED), o que impede publicação duplicada.
/// </summary>
public static class PublicationStateMachine
{
    private static readonly Dictionary<PublicationState, PublicationState[]> Allowed = new()
    {
        [Pending] = [Validating, Cancelled],
        [Validating] = [Scheduled, Failed, Cancelled],
        [Scheduled] = [Uploading, Validating, Cancelled],
        [Uploading] = [Processing, Published, RetryWait, Failed, Unknown, ProviderQueued, ManualRequired, NeedsReconciliation],
        // Processing -> Cancelled só pela publicação manual (o usuário avisou que não vai publicar).
        // O cancelamento pela fila não usa essa transição: lá, conteúdo em processamento pode já estar na plataforma.
        [Processing] = [Published, RetryWait, Failed, Unknown, Cancelled, ProviderQueued, ManualRequired, NeedsReconciliation],
        [RetryWait] = [Uploading, Failed, Cancelled],
        [Unknown] = [Published, Processing, RetryWait, Failed, ProviderQueued, ManualRequired, NeedsReconciliation],
        // Aceita pelo provedor: só sai pelo que o provedor informar (nunca volta para UPLOADING).
        [ProviderQueued] = [Published, Processing, Failed, Unknown, ManualRequired, NeedsReconciliation],
        // Ação manual: o usuário publica (PUBLISHED), desiste (CANCELLED) ou o provedor informa outro estado.
        [ManualRequired] = [Published, Cancelled, Failed, Unknown, ProviderQueued, Processing, NeedsReconciliation],
        // Bloqueada: só o usuário (ou uma consulta que finalmente responda) tira daqui. Nunca vai direto para UPLOADING.
        [NeedsReconciliation] = [Published, Failed, Cancelled, ProviderQueued, Processing, ManualRequired],
        [Failed] = [Scheduled, Cancelled],
        [Cancelled] = [Scheduled],
        [Published] = [],
    };

    /// <summary>Estados em que o conteúdo pode já estar (ou vir a estar) na plataforma: nada novo é enviado.</summary>
    public static bool IsInFlight(PublicationState state) =>
        state is Uploading or Processing or Unknown or ProviderQueued or ManualRequired or NeedsReconciliation;

    public static bool CanTransition(PublicationState from, PublicationState to) =>
        Allowed[from].Contains(to);

    public static bool IsTerminal(PublicationState state) =>
        state is Published or Failed or Cancelled;

    public static void EnsureCanTransition(PublicationState from, PublicationState to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException($"Transição de publicação inválida: {from} -> {to}.");
        }
    }
}
