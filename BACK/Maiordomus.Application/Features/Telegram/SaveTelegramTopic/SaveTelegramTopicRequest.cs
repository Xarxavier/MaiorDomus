namespace Maiordomus.Application.Features.Telegram.SaveTelegramTopic;

/// <param name="Key">The assistant's key or a project key (<c>WorkspaceProjects</c>).</param>
/// <param name="Machine">The PC chosen for the project; text typed in the topic goes there.</param>
public sealed record SaveTelegramTopicRequest(Guid UserId, long ChatId, string Key, int ThreadId, string Title, string? Machine, string? TabId);
