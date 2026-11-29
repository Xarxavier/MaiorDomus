namespace Maiordomus.Application.Features.Conversations.RecordAgentError;

public interface IRecordAgentErrorHandler
{
    /// <summary>
    /// Fails an in-flight prompt the agent could not answer, freeing the queue. Returns the chat to
    /// tell, or null when the prompt is unknown, not the user's, or not in flight.
    /// </summary>
    Task<RecordAgentErrorResponse?> ExecuteAsync(CancellationToken ct, RecordAgentErrorRequest request);
}
