using System.Globalization;
using Maiordomus.Application.Common.Abstractions;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>Everything the bot says on its own. Plain text: no parse mode, so nothing needs escaping.</summary>
public static class TelegramBotTexts
{
    public const string Linked = "Your Telegram chat is now linked. Send me a message and your agent will answer. /help lists the commands.";

    public const string Offline = "Your agent is offline; I'll deliver this when it reconnects.";

    public const string NewConversation = "Started a new conversation. Your next message opens a fresh Claude session.";

    public const string PrivateChatOnly = "Maiordomus only works in a private chat with this bot. Open a direct chat with me to use it.";

    public const string OnlyText = "I can only read text messages for now.";

    public const string Help =
        "Send any text and your agent answers it.\n" +
        "/new - start a fresh conversation\n" +
        "/status - is your agent online?\n" +
        "/help - this message";

    public static string NotLinked(string? publicBaseUrl) =>
        string.IsNullOrWhiteSpace(publicBaseUrl)
            ? "This chat is not linked to a Maiordomus account. Link it from your Maiordomus panel."
            : $"This chat is not linked to a Maiordomus account. Link it at {publicBaseUrl}";

    public static string InvalidLinkCode(string? publicBaseUrl) =>
        string.IsNullOrWhiteSpace(publicBaseUrl)
            ? "That link code is invalid or expired. Create a new one in your Maiordomus panel."
            : $"That link code is invalid or expired. Create a new one at {publicBaseUrl}";

    public static string Status(AgentPresence presence)
    {
        var state = presence.Online
            ? presence.AgentVersion is { Length: > 0 } version ? $"Your agent is online (version {version})." : "Your agent is online."
            : "Your agent is offline.";
        var seen = presence.LastSeenAt is { } lastSeen
            ? $" Last seen {lastSeen.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC."
            : " It has not connected since the server started.";
        return state + seen;
    }
}
