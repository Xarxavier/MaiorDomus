namespace Maiordomus.Application.Features.Tokens.RevokeToken;

public interface IRevokeTokenHandler
{
    /// <summary>
    /// Revokes one of the caller's tokens; it stops authenticating immediately. Another user's token, or
    /// one already revoked, is not found: callers cannot probe token ids that are not theirs.
    /// </summary>
    Task<RevokeTokenResponse> ExecuteAsync(CancellationToken ct, RevokeTokenRequest request);
}
