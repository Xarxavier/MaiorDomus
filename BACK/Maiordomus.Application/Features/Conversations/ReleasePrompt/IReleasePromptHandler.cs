namespace Maiordomus.Application.Features.Conversations.ReleasePrompt;

public interface IReleasePromptHandler
{
    /// <summary>
    /// Puts a claimed prompt that could not go out (its target machine left meanwhile) back in the queue, so
    /// the next claim (for a machine still live) gets it as a fresh prompt. False when it is unknown, not the user's, or no
    /// longer in flight.
    /// </summary>
    Task<bool> ExecuteAsync(CancellationToken ct, ReleasePromptRequest request);
}
