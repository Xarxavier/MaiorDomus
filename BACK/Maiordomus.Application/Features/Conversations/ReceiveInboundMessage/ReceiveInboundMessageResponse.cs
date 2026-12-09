namespace Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;

/// <param name="Duplicate">True when the channel message was already stored; the caller must not relay it again.</param>
/// <param name="Ahead">
/// How many of the user's prompts were in flight or waiting when this one was stored (always 0 for a duplicate): more
/// than 0 means it waits its turn instead of going to the agent at once.
/// </param>
public sealed record ReceiveInboundMessageResponse(Guid MessageId, Guid ConversationId, bool Duplicate, int Ahead = 0);
