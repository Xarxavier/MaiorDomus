namespace Maiordomus.Application.Features.Conversations.BuildConversationContext;

public interface IBuildConversationContextHandler
{
    /// <summary>
    /// Builds what the agent may put in front of a prompt: the server's record of the conversation for a fresh Claude
    /// session (memory, summary, recent turns since the last reset) and the turns a resumed session missed. Replies written
    /// by tainted runs are withheld in both.
    /// </summary>
    Task<BuildConversationContextResponse> ExecuteAsync(CancellationToken ct, BuildConversationContextRequest request);
}
