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
    /// Sends text like <see cref="SendAsync"/>, telling apart a text that provably never reached the chat app
    /// (<see cref="ChatDelivery.NotSent"/>: safe to send again later) from one that was refused or may have arrived
    /// (<see cref="ChatDelivery.Failed"/>: never sent again, so the user never gets it twice). A channel that cannot tell
    /// reports every failure as <see cref="ChatDelivery.Failed"/>.
    /// </summary>
    async Task<ChatDelivery> DeliverAsync(string externalChatId, string text, CancellationToken ct) =>
        await SendAsync(externalChatId, text, ct) ? ChatDelivery.Delivered : ChatDelivery.Failed;

    /// <summary>
    /// Sets one emoji reaction on a message the user wrote. <paramref name="channelMessageId"/> is the id
    /// stored with the message, in the channel's own format; the channel checks it belongs to
    /// <paramref name="externalChatId"/>. False when the reaction could not be set: a reaction is a
    /// courtesy, so callers report it instead of failing the turn.
    /// </summary>
    Task<bool> ReactAsync(string externalChatId, string channelMessageId, string emoji, CancellationToken ct);

    /// <summary>
    /// Shows on the chat that the assistant is working on the user's prompt (sent to the agent just now), until
    /// the prompt is no longer in flight or <see cref="StopWorkingAsync"/> is called. A courtesy: it returns at
    /// once, never throws and never delays the queue; one indicator per chat, a new prompt replaces the previous one.
    /// With <paramref name="canStop"/> the indicator offers the user a way to stop the turn (the agent carrying the
    /// prompt can cancel it); called again for the same prompt with true, it starts offering it.
    /// </summary>
    Task ShowWorkingAsync(Guid userId, Guid promptId, string externalChatId, bool canStop, CancellationToken ct);

    /// <summary>
    /// Shows <paramref name="label"/> (a fixed text, never agent input) on the chat's working indicator of
    /// <paramref name="promptId"/>, at once and on later refreshes. Nothing happens when the indicator shows another
    /// prompt or is stopped. A courtesy: never throws.
    /// </summary>
    Task ShowProgressAsync(string externalChatId, Guid promptId, string label, CancellationToken ct);

    /// <summary>
    /// Ends the chat's working indicator for <paramref name="promptId"/> before its reply (or error) is sent, so
    /// nothing announces work after the answer; an indicator already showing a newer prompt is left alone. Once it
    /// returns no indicator update for that prompt is in flight or still to come. Never throws.
    /// </summary>
    Task StopWorkingAsync(string externalChatId, Guid promptId, CancellationToken ct);
}

/// <summary>How handing a text to a chat went; see <see cref="IChatChannel.DeliverAsync"/>.</summary>
public enum ChatDelivery
{
    Delivered,
    NotSent,
    Failed,
}
