namespace Maiordomus.Application.Features.Vault.GetVault;

public interface IGetVaultHandler
{
    /// <summary>The caller's vault; <see cref="Exceptions.NotFoundException"/> when the user has none yet.</summary>
    Task<GetVaultResponse> ExecuteAsync(CancellationToken ct, GetVaultRequest request);
}
