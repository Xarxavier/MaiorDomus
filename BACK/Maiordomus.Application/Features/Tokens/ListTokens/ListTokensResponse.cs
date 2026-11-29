namespace Maiordomus.Application.Features.Tokens.ListTokens;

public sealed record ListTokensResponse(IReadOnlyList<TokenItem> Items);

public sealed record TokenItem(Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);
