namespace Maiordomus.Application.Features.Telegram.SaveTelegramTopic;

public interface ISaveTelegramTopicHandler
{
    /// <summary>Creates or updates the user's topic for a key, only when the chat is still the user's linked one.</summary>
    Task<SaveTelegramTopicResponse> ExecuteAsync(CancellationToken ct, SaveTelegramTopicRequest request);
}
