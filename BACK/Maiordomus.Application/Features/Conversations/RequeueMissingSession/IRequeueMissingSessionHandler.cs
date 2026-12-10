namespace Maiordomus.Application.Features.Conversations.RequeueMissingSession;

public interface IRequeueMissingSessionHandler
{
    /// <summary>
    /// The agent resumed the machine's session and Claude did not find it (its files are gone). The machine's session row is
    /// forgotten (a legacy offer ends too) and the prompt goes back to the queue, so the next claim sends it as a new session
    /// with the conversation's context. False when the prompt is unknown, not the user's or no longer in flight.
    /// </summary>
    Task<bool> ExecuteAsync(CancellationToken ct, RequeueMissingSessionRequest request);
}
