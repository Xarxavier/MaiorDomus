namespace Maiordomus.Application.Features.Conversations.RecordAgentReply;

public interface IRecordAgentReplyHandler
{
    /// <summary>
    /// Stores the agent's answer, marks the prompt answered and keeps the reported session. Returns
    /// where to deliver it, or null when the prompt is unknown, not the user's, or already answered.
    /// </summary>
    Task<RecordAgentReplyResponse?> ExecuteAsync(CancellationToken ct, RecordAgentReplyRequest request);
}
