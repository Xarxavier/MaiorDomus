namespace Maiordomus.Application.Features.Conversations.SearchConversation;

public interface ISearchConversationHandler
{
    /// <summary>
    /// Searches the messages of the user's assistant conversation (by default since the last reset). Replies written by
    /// tainted runs are never matched nor returned.
    /// </summary>
    Task<SearchConversationResponse> ExecuteAsync(CancellationToken ct, SearchConversationRequest request);
}
