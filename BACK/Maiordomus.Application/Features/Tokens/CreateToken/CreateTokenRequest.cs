namespace Maiordomus.Application.Features.Tokens.CreateToken;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="Name">Label to recognize the token later (for example the machine running the agent).</param>
public sealed record CreateTokenRequest(Guid UserId, string? Name);
