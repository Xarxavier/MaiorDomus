namespace Maiordomus.Application.Features.Tokens.ResolveToken;

public interface IResolveTokenHandler
{
    /// <summary>
    /// The owner of a live bearer token, or null when the token is malformed, unknown or revoked.
    /// Used by the bearer authentication scheme on every agent and MCP request.
    /// </summary>
    Task<ResolveTokenResponse?> ExecuteAsync(CancellationToken ct, ResolveTokenRequest request);
}
