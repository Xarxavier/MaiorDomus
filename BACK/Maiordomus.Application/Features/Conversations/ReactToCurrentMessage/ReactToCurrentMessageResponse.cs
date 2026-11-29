namespace Maiordomus.Application.Features.Conversations.ReactToCurrentMessage;

/// <param name="Emoji">The reaction as sent to the channel (normalized form).</param>
/// <param name="Reacted">False when the channel could not set it; the reply should go on regardless.</param>
public sealed record ReactToCurrentMessageResponse(string Emoji, bool Reacted);
