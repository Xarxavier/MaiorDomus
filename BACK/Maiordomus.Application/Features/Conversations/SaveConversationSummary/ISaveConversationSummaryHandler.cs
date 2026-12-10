namespace Maiordomus.Application.Features.Conversations.SaveConversationSummary;

public interface ISaveConversationSummaryHandler
{
    /// <summary>
    /// Replaces the rolling summary of the conversation of the user's in-flight prompt. Refused without a prompt in flight
    /// (<c>msnConversationNoCurrentPrompt</c>) and for a run that may have email content in it
    /// (<c>msnConversationSummaryTainted</c>): a summary reaches every fresh session, which must start clean.
    /// </summary>
    Task<SaveConversationSummaryResponse> ExecuteAsync(CancellationToken ct, SaveConversationSummaryRequest request);
}
