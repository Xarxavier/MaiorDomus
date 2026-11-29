namespace Maiordomus.Application.Features.Telegram.GetTelegramChat;

public interface IGetTelegramChatHandler
{
    /// <summary>The chat linked to the user, or null when none is; used to push messages the user did not ask for.</summary>
    Task<GetTelegramChatResponse> ExecuteAsync(CancellationToken ct, GetTelegramChatRequest request);
}
