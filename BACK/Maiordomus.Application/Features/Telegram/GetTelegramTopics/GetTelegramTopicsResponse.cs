namespace Maiordomus.Application.Features.Telegram.GetTelegramTopics;

public sealed record GetTelegramTopicsResponse(IReadOnlyList<TelegramTopicItem> Topics);

/// <param name="Machine">The PC last chosen for the project, if any.</param>
/// <param name="TabId">The tab last used on that PC, if any.</param>
public sealed record TelegramTopicItem(string Key, int ThreadId, string Title, string? Machine, string? TabId);
