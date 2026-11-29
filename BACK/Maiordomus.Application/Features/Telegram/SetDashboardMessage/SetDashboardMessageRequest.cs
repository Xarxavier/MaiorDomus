namespace Maiordomus.Application.Features.Telegram.SetDashboardMessage;

/// <param name="ChatId">The chat the message was sent to; nothing is stored when the user's link moved to another chat meanwhile.</param>
public sealed record SetDashboardMessageRequest(Guid UserId, long ChatId, int? MessageId);
