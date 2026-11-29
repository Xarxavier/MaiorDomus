namespace Maiordomus.Application.Features.Telegram.CreateLinkCode;

/// <param name="Code">Shown once; only its hash is stored.</param>
public sealed record CreateLinkCodeResponse(string Code, DateTimeOffset ExpiresAt);
