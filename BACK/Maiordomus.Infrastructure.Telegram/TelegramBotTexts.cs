using System.Globalization;
using System.Text;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Workspace;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>Everything the bot says on its own. Plain text: no parse mode, so nothing needs escaping.</summary>
public static class TelegramBotTexts
{
    public const string Linked = "Your Telegram chat is now linked. Send me a message and your agent will answer. /help lists the commands.";

    public const string Offline = "Your agent is offline; I'll deliver this when it reconnects.";

    public const string NewConversation = "Started a new conversation. Your next message opens a fresh Claude session.";

    public const string PrivateChatOnly = "Maiordomus only works in a private chat with this bot. Open a direct chat with me to use it.";

    public const string OnlyText = "I can only read text messages for now.";

    public const string WorkUnavailable = "Work mode needs a terminal with the Maiordomus bridge on one of your PCs, and none is online.";

    public const string AssistantMode = "🏠 Assistant mode: your messages go to the assistant (finances, notes, reminders, memory).";

    public const string PickTab = "Pick a tab first: /tabs or the dashboard buttons (/panel).";

    public const string TextTooLongForTerminal = "That message is too long for a terminal (16 000 characters at most).";

    public const string ShellModeNotAllowed = "Lines starting with ! run shell commands in the terminal, so they cannot be sent from chat. Rephrase that line or type it at the computer.";

    public const string UnknownPc = "I don't know that PC. /pcs lists yours.";

    public const string UnknownTab = "I don't know that tab. /tabs lists the tabs of the selected PC.";

    public const string UnknownButton = "That button is no longer valid. /panel shows a fresh dashboard.";

    public const string Help =
        "Send any text: in Assistant mode your agent answers it; in Work mode it is typed into the selected terminal tab.\n" +
        "/panel - live dashboard with buttons\n" +
        "/pcs - your PCs, /pc <name> - select one\n" +
        "/tabs - terminal tabs, /tab <number|title> - select one\n" +
        "/work - Work mode (drive a terminal tab)\n" +
        "/home - Assistant mode\n" +
        "/clear - clear the selected tab (Work) or start a fresh conversation (Assistant)\n" +
        "/new - start a fresh conversation\n" +
        "/status - are your agents online?\n" +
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
            ? $" Last seen {Time(lastSeen)} UTC."
            : " It has not connected since the server started.";
        return state + seen;
    }

    /// <summary>The overall line, then one line per machine when the user has more than the unnamed default one.</summary>
    public static string Status(AgentPresence presence, IReadOnlyList<MachinePresence> machines)
    {
        var text = new StringBuilder(Status(presence));
        if (machines is [{ Name: BridgeRules.DefaultMachine, BridgeAvailable: false }] or [])
        {
            return text.ToString();
        }

        foreach (var machine in machines)
        {
            text.Append('\n').Append(machine.Online ? "🟢 " : "⚪ ").Append(machine.Name)
                .Append(machine.Online ? " online" : $" offline since {Time(machine.LastSeenAt)} UTC")
                .Append(machine.AgentVersion is { Length: > 0 } version ? $", agent {version}" : string.Empty)
                .Append(machine.BridgeAvailable ? $", terminal with {machine.Tabs.Count} tab(s)" : string.Empty);
        }

        return text.ToString();
    }

    private static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
