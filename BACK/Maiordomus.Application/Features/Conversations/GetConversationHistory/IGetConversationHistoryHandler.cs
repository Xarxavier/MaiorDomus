namespace Maiordomus.Application.Features.Conversations.GetConversationHistory;

public interface IGetConversationHistoryHandler
{
    /// <summary>
    /// Pages through the messages of the user's assistant conversation, newest first. By default only since the last reset.
    /// Replies written by tainted runs come back withheld, whoever asks.
    /// </summary>
    Task<GetConversationHistoryResponse> ExecuteAsync(CancellationToken ct, GetConversationHistoryRequest request);
}
