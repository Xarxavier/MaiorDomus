namespace Maiordomus.Application.Features.Telegram.ResolveTelegramChat;

public interface IResolveTelegramChatHandler
{
    /// <summary>The user a chat is linked to; null means the chat is a stranger and nothing it sends reaches an agent.</summary>
    Task<ResolveTelegramChatResponse> ExecuteAsync(CancellationToken ct, ResolveTelegramChatRequest request);
}
