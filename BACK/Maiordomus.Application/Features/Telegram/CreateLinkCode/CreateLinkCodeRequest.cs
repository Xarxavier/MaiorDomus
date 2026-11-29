namespace Maiordomus.Application.Features.Telegram.CreateLinkCode;

/// <param name="UserId">Taken from the authenticated session, never from the request body.</param>
public sealed record CreateLinkCodeRequest(Guid UserId);
