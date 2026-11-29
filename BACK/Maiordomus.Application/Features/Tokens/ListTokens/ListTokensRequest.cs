namespace Maiordomus.Application.Features.Tokens.ListTokens;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
public sealed record ListTokensRequest(Guid UserId);
