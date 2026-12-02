namespace Maiordomus.Application.Features.Vault.GetVault;

/// <param name="Revision">The version to send back as <c>expectedRevision</c> when writing.</param>
/// <param name="Blob">The encrypted envelope exactly as the agent stored it.</param>
public sealed record GetVaultResponse(int Revision, string Blob);
