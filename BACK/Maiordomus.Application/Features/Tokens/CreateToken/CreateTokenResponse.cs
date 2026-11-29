namespace Maiordomus.Application.Features.Tokens.CreateToken;

public sealed record CreateTokenResponse(Guid Id, string Name, string Token, DateTimeOffset CreatedAt);
