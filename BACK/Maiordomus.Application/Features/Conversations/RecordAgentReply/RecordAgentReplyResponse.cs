namespace Maiordomus.Application.Features.Conversations.RecordAgentReply;

/// <summary>Where the reply goes: the chat of the conversation the prompt came from.</summary>
/// <param name="ReplyId">The stored reply, for recording how its delivery went.</param>
/// <param name="Queued">
/// An earlier reply of the user is still undelivered (or being handed over): this one waits behind it and goes out after
/// it (<c>GetUndeliveredReplies</c>), not now. Either way the reply is stored undelivered until its hand-over is recorded.
/// </param>
public sealed record RecordAgentReplyResponse(Guid ConversationId, string Channel, string ExternalChatId, string Text, Guid ReplyId = default, bool Queued = false);
