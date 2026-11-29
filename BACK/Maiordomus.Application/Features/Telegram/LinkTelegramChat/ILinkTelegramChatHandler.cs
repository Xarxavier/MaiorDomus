namespace Maiordomus.Application.Features.Telegram.LinkTelegramChat;

public interface ILinkTelegramChatHandler
{
    /// <summary>Consumes a live link code and binds the chat to the code's user. A bad code links nothing.</summary>
    Task<LinkTelegramChatResponse> ExecuteAsync(CancellationToken ct, LinkTelegramChatRequest request);
}
