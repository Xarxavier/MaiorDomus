namespace Maiordomus.Application.Features.Telegram.GetTelegramTopics;

public interface IGetTelegramTopicsHandler
{
    /// <summary>The topics the bot created for the user in this chat (a handful: the assistant's and one per project).</summary>
    Task<GetTelegramTopicsResponse> ExecuteAsync(CancellationToken ct, GetTelegramTopicsRequest request);
}
