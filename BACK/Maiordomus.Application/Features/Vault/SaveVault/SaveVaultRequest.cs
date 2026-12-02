namespace Maiordomus.Application.Features.Vault.SaveVault;

/// <param name="ExpectedRevision">The revision the agent read (0 when it found no vault and creates it).</param>
/// <param name="Blob">The new encrypted envelope; opaque to the server.</param>
public sealed record SaveVaultRequest(Guid UserId, int ExpectedRevision, string? Blob);
