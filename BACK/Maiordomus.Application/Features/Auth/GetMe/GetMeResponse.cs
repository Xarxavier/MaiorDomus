namespace Maiordomus.Application.Features.Auth.GetMe;

/// <summary>The <c>Me</c> contract the frontend and the agent read.</summary>
public sealed record GetMeResponse(
    Guid Id,
    string Email,
    string? DisplayName,
    bool IsAdmin,
    bool TelegramLinked,
    DateTimeOffset CreatedAt);
