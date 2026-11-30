namespace Maiordomus.Application.Features.Conversations.GetLastReply;

public interface IGetLastReplyHandler
{
    /// <summary>
    /// The assistant's last reply in the user's conversation on a channel, or null when there is none since the
    /// conversation was last started over (<c>/new</c>): shown again when the chat switches back to the assistant.
    /// </summary>
    Task<GetLastReplyResponse> ExecuteAsync(CancellationToken ct, GetLastReplyRequest request);
}
