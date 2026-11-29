namespace Maiordomus.Application.Common.Abstractions;

/// <summary>
/// A chat app the server relays through (Telegram today). Adding a channel means adding one
/// implementation; the relay picks it by <see cref="Name"/>, the value stored in <c>conversations.channel</c>.
/// </summary>
public interface IChatChannel
{
    string Name { get; }

    /// <summary>Sends text to a chat of this channel; false when it could not be delivered.</summary>
    Task<bool> SendAsync(string externalChatId, string text, CancellationToken ct);

    /// <summary>
    /// Sets one emoji reaction on a message the user wrote. <paramref name="channelMessageId"/> is the id
    /// stored with the message, in the channel's own format; the channel checks it belongs to
    /// <paramref name="externalChatId"/>. False when the reaction could not be set: a reaction is a
    /// courtesy, so callers report it instead of failing the turn.
    /// </summary>
    Task<bool> ReactAsync(string externalChatId, string channelMessageId, string emoji, CancellationToken ct);
}
