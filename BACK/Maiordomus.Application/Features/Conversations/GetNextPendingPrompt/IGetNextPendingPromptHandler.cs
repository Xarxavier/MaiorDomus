namespace Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;

public interface IGetNextPendingPromptHandler
{
    /// <summary>
    /// Fails prompts in flight for longer than the timeout, then marks the oldest pending prompt
    /// <c>delivered</c> and returns it, unless another prompt is still in flight.
    /// </summary>
    Task<GetNextPendingPromptResponse> ExecuteAsync(CancellationToken ct, GetNextPendingPromptRequest request);
}
