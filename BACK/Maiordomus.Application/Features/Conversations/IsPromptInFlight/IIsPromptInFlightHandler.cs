namespace Maiordomus.Application.Features.Conversations.IsPromptInFlight;

public interface IIsPromptInFlightHandler
{
    /// <summary>
    /// Whether the user's prompt is with the agent right now (<c>delivered</c>): the chat shows the assistant is
    /// working while it is. False for any other status, an unknown id or another user's prompt.
    /// </summary>
    Task<IsPromptInFlightResponse> ExecuteAsync(CancellationToken ct, IsPromptInFlightRequest request);
}
