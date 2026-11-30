namespace Maiordomus.Application.Features.Conversations.CancelPendingPrompts;

public interface ICancelPendingPromptsHandler
{
    /// <summary>
    /// Fails every prompt of the user that is still waiting or in flight (<c>/sleep</c>): none is ever sent or
    /// answered again, so a cancelled run never repeats its side effects. A late reply to one is ignored.
    /// </summary>
    Task<CancelPendingPromptsResponse> ExecuteAsync(CancellationToken ct, CancelPendingPromptsRequest request);
}
