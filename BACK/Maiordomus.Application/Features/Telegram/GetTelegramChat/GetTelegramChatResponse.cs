namespace Maiordomus.Application.Features.Telegram.GetTelegramChat;

/// <param name="DashboardMessageId">The bot message showing the user's live dashboard in that chat, if any.</param>
public sealed record GetTelegramChatResponse(long? ChatId, int? DashboardMessageId = null);
