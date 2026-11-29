namespace Maiordomus.Application.Features.Telegram.UnlinkTelegram;

/// <param name="UserId">Taken from the authenticated principal, never from the request body.</param>
public sealed record UnlinkTelegramRequest(Guid UserId);
