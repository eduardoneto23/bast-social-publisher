using Bast.Application;

namespace Bast.Connectors.Runway;

public sealed record RunwayStatus(bool Connected, double? CreditBalance, string Message);

public sealed record RunwayKeyResult(bool Ok, string Message);

/// <summary>Chave da API do Runway, guardada cifrada (DPAPI). A chave nunca é devolvida pela API do painel.</summary>
public sealed class RunwayAuth(ISecretStore secrets, RunwayClient client)
{
    internal const string KeySecret = "runway.api-key";

    public bool IsConfigured => secrets.Exists(KeySecret);

    internal string? Key => secrets.Get(KeySecret);

    public async Task<RunwayStatus> StatusAsync(bool checkBalance, CancellationToken ct)
    {
        if (Key is not { } key) return new RunwayStatus(false, null, "Runway não conectado: rode scripts\\connect-runway.ps1.");
        if (!checkBalance) return new RunwayStatus(true, null, "Runway conectado.");
        try
        {
            var balance = await client.GetCreditBalanceAsync(key, ct);
            return new RunwayStatus(true, balance, balance is { } b ? $"Runway conectado: {b:0} créditos." : "Runway conectado.");
        }
        catch (RunwayAuthException)
        {
            return new RunwayStatus(true, null, "O Runway recusou a chave guardada: conecte de novo com scripts\\connect-runway.ps1.");
        }
        catch (RunwayException ex)
        {
            return new RunwayStatus(true, null, $"Runway conectado, mas não foi possível ler o saldo agora ({ex.Message}).");
        }
    }

    /// <summary>Confere a chave no Runway e guarda. Chave recusada não é guardada.</summary>
    public async Task<RunwayKeyResult> SaveKeyAsync(string? key, CancellationToken ct)
    {
        key = key?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 500 || key.Any(char.IsWhiteSpace))
        {
            return new RunwayKeyResult(false, "Chave inválida: copie a chave inteira do portal de desenvolvedor do Runway.");
        }

        try
        {
            var balance = await client.GetCreditBalanceAsync(key, ct);
            secrets.Set(KeySecret, key);
            return new RunwayKeyResult(true, balance is { } b ? $"Runway conectado. Saldo: {b:0} créditos." : "Runway conectado.");
        }
        catch (RunwayAuthException)
        {
            return new RunwayKeyResult(false, "O Runway recusou essa chave. Nada foi guardado.");
        }
        catch (RunwayException ex)
        {
            // Sem como conferir agora (rede, Runway fora do ar): guarda e avisa; o primeiro pedido confirma.
            secrets.Set(KeySecret, key);
            return new RunwayKeyResult(true, $"Chave guardada, mas não deu para conferir no Runway agora ({ex.Message}).");
        }
    }

    public void Disconnect() => secrets.Delete(KeySecret);
}
