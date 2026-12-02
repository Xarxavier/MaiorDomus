namespace Maiordomus.Application.Features.Vault.SaveVault;

public interface ISaveVaultHandler
{
    /// <summary>
    /// Replaces the caller's vault when <see cref="SaveVaultRequest.ExpectedRevision"/> is still the current
    /// revision (0 creates it); otherwise <see cref="Exceptions.ConflictException"/>, so the agent re-reads and retries.
    /// </summary>
    Task<SaveVaultResponse> ExecuteAsync(CancellationToken ct, SaveVaultRequest request);
}
