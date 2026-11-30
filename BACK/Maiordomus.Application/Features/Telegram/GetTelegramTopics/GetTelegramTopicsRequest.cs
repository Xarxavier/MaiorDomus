namespace Maiordomus.Application.Features.Telegram.GetTelegramTopics;

public sealed record GetTelegramTopicsRequest(Guid UserId, long ChatId);
