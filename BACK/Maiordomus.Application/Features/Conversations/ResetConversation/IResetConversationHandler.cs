namespace Maiordomus.Application.Features.Conversations.ResetConversation;

public interface IResetConversationHandler
{
    /// <summary>Forgets the Claude session of the user's conversation on a channel, so the next prompt starts a new one.</summary>
    Task<ResetConversationResponse> ExecuteAsync(CancellationToken ct, ResetConversationRequest request);
}
