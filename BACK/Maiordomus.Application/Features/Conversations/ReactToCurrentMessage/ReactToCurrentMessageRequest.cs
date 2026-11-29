namespace Maiordomus.Application.Features.Conversations.ReactToCurrentMessage;

/// <param name="UserId">The authenticated caller. There is deliberately no chat or message id: the model
/// can only react on the message its own user just sent.</param>
public sealed record ReactToCurrentMessageRequest(Guid UserId, string Emoji);
