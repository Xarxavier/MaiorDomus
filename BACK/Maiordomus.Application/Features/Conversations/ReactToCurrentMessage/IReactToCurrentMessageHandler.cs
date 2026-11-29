namespace Maiordomus.Application.Features.Conversations.ReactToCurrentMessage;

public interface IReactToCurrentMessageHandler
{
    /// <summary>
    /// Reacts with one standard emoji on the user's message the agent is answering now, or else the one
    /// answered last within <see cref="ReactToCurrentMessageHandler.RecentWindow"/>. Fails with
    /// <c>msnReactionEmojiNotAllowed</c> or <c>msnReactionNoMessage</c>.
    /// </summary>
    Task<ReactToCurrentMessageResponse> ExecuteAsync(CancellationToken ct, ReactToCurrentMessageRequest request);
}
