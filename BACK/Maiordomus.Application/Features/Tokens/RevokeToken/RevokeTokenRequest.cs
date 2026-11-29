namespace Maiordomus.Application.Features.Tokens.RevokeToken;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
public sealed record RevokeTokenRequest(Guid UserId, Guid TokenId);
