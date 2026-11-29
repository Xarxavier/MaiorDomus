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
}
