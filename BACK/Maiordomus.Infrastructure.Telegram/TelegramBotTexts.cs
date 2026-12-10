using System.Globalization;
using System.Text;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Exceptions;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>Everything the bot says on its own. Plain text: no parse mode, so nothing needs escaping.</summary>
public static class TelegramBotTexts
{
    public const string Linked = "Your Telegram chat is now linked. Send me a message and your agent will answer. /help lists the commands.";

    public const string Offline = "Your agent is offline; I'll deliver this when it reconnects.";

    /// <summary>A message stored while another of the user's prompts is in flight or waiting ahead of it.</summary>
    public const string Queued = "Queued — I'll answer when the current one finishes.";

    /// <summary>The working indicator's text until the agent reports a tool (Telegram's own placeholder says the same).</summary>
    public const string Thinking = "Thinking…";

    /// <summary>Labels the user's own message, typed at the computer in that tab, shown in chat before Claude's reply to it.</summary>
    public static string YouFrom(string machine, string tab) => $"🗣 You · from {machine} · {tab}";

    /// <summary>Follows a quoted message the terminal had to cut.</summary>
    public const string Truncated = "(truncated)";

    /// <summary>Follows a quoted message in which something shaped like a secret was replaced by a mask.</summary>
    public const string SomeValuesHidden = "(some values hidden)";

    public const string EchoOn = "🗣 Echo is on: what you type in a terminal tab shows here, quoted, before Claude's reply. /echo off stops it.";

    public const string EchoOff = "🔇 Echo is off: only Claude's replies from your terminal tabs show here. /echo on turns it back on.";

    public const string EchoUsage = "Use /echo on or /echo off.";

    public const string NewConversation = "Started a new conversation. Your next message opens a fresh Claude session.";

    public const string PrivateChatOnly = "Maiordomus only works in a private chat with this bot. Open a direct chat with me to use it.";

    public const string OnlyText = "I can only read text messages and voice notes for now.";

    /// <summary>The draft shown while a voice note is being transcribed, before it reaches the assistant.</summary>
    public const string Transcribing = "🎙 Transcribing…";

    public const string NothingUnderstood = "🎙 I couldn't make out any words in that voice note. Try again, or write it.";

    public const string VoiceNotesBusy = "🎙 I'm still transcribing your previous voice notes. Send this one again once they're done.";

    /// <summary>The server stopped (a restart or a deploy) while a voice note was waiting or being transcribed.</summary>
    public const string VoiceInterrupted = "🎙 I was restarting and couldn't finish that voice note, so it did not reach the assistant. Please send it again.";

    /// <summary>Why a voice note did not reach the assistant, by the <c>msn*</c> code of the refusal or failure.</summary>
    public static string VoiceNotDelivered(string errorCode) => errorCode switch
    {
        ErrorCodes.TranscriptionDisabled => "🎙 Voice notes are not set up on this server, so I can't listen to them. Please write your message instead.",
        ErrorCodes.VoiceTooLong => "🎙 That voice note is longer than 5 minutes, too long for me to transcribe. Send a shorter one, or write it.",
        ErrorCodes.VoiceTooLarge => "🎙 That audio is over 20 MB, too big for me to download. Send a shorter one, or write it.",
        ErrorCodes.TranscriptionTimeout => "🎙 Transcribing that voice note took too long, so it did not reach the assistant. Try a shorter one, or write it.",
        ErrorCodes.TranscriptionBusy => "🎙 I'm transcribing a lot of voice notes right now, so I didn't take that one. Try again in a minute, or write it.",
        ErrorCodes.VoiceRateLimited => "🎙 You've sent many voice notes in the last few minutes, so I didn't take that one. Try again in a few minutes, or write it.",
        ErrorCodes.TranscriptionUnavailable => "🎙 The transcription service is not available right now, so that voice note did not reach the assistant. Try again later, or write it.",
        _ => "🎙 I couldn't transcribe that voice note, so it did not reach the assistant. Try again, or write it.",
    };

    public const string WorkUnavailable = "Work mode needs a terminal with the Maiordomus bridge on one of your PCs, and none is online.";

    public const string AssistantMode = "🏠 Assistant mode: your messages go to the assistant (finances, notes, reminders, memory).";

    public const string PickTab = "Pick a tab first: /tabs or the dashboard buttons (/panel).";

    public const string TextTooLongForTerminal = "That message is too long for a terminal (16 000 characters at most).";

    public const string TooManyQueued = "Too many texts are already waiting for your terminals. /queue lists them; cancel some or wait until they go out.";

    public const string DeliveryNotWaiting = "That text is no longer waiting. /queue lists the ones that are.";

    public const string ShellModeNotAllowed = "Lines starting with ! run shell commands in the terminal, so they cannot be sent from chat. Rephrase that line or type it at the computer.";

    public const string UnknownPc = "I don't know that PC. /pcs lists yours.";

    public const string UnknownTab = "I don't know that tab. /tabs lists the tabs of the selected PC.";

    public const string UnknownButton = "That button is no longer valid. /panel shows a fresh dashboard.";

    public const string WorkOff = "🔌 Work is off: your PCs stop their terminal bridges and only the assistant answers. /workon turns it back on.";

    public const string WorkOn = "🔌 Work is on: your PCs reconnect their terminals in a few seconds. /work switches to Work mode.";

    public const string WorkIsOff = "Work is off. /workon turns it back on.";

    public const string Sleeping = "😴 The assistant is asleep: your PCs disconnect and stop everything, and messages you send now are not kept. /wake wakes it up.";

    public const string Asleep = "😴 The assistant is asleep, so this was not kept. /wake wakes it up.";

    public const string Waking = "☀️ Waking up: your PCs reconnect within about 30 seconds.";

    public const string AlreadyAwake = "The assistant is already awake.";

    /// <summary>Messages still waiting or in progress at <c>/sleep</c> are dropped for good: a cancelled run is never replayed.</summary>
    public static string PromptsCancelled(int count) => count == 1
        ? "⏹ The message that was waiting or in progress was cancelled by /sleep and will not be answered."
        : $"⏹ {count} messages that were waiting or in progress were cancelled by /sleep and will not be answered.";

    public const string Help =
        "Send any text: in Assistant mode your agent answers it; in Work mode it is typed into the selected terminal tab.\n" +
        "/panel - live dashboard with buttons\n" +
        "/pcs - your PCs, /pc <name> - select one\n" +
        "/tabs - terminal tabs, /tab <number|title> - select one\n" +
        "/work - Work mode (drive a terminal tab)\n" +
        "/home or /asistente - Assistant mode\n" +
        "/clear - clear the selected tab (Work) or start a fresh conversation (Assistant)\n" +
        "/new - start a fresh conversation\n" +
        "/workoff - turn Work off on all your PCs (only the assistant runs), /workon - turn it back on\n" +
        "/echo on, /echo off - show what you type in a terminal tab here before Claude's reply (on by default)\n" +
        "/sleep - put the assistant to sleep (your PCs disconnect), /wake - wake it up\n" +
        "/status - are your agents online?\n" +
        "/queue - texts waiting for your terminals (offline PC, open prompt...), with buttons to cancel them\n" +
        "/topics_reset - delete the topics the bot made in this chat and start them from zero\n" +
        "/help - this message";

    /// <summary>Help in topic mode: the topic decides where text goes, so there are no modes to switch.</summary>
    public const string TopicsHelp =
        "Each conversation has its own topic: 🏠 Asistente for your assistant, and one 📁 topic per project " +
        "(the same git repository on several PCs is one project).\n" +
        "/panel - pick a PC, then a project, to open its topic\n" +
        "In a project's topic, text is typed into its terminal tab; /pc - which PC it goes to, /pc <name> - send it to another PC; " +
        "/clear - clear that tab; other slash commands go to the tab's Claude.\n" +
        "In 🏠 Asistente: /clear or /new - start a fresh conversation.\n" +
        "/asistente - a link to 🏠 Asistente, from any topic\n" +
        "/workoff - turn Work off on all your PCs (only the assistant runs), /workon - turn it back on\n" +
        "/echo on, /echo off - show what you type in a terminal tab here before Claude's reply (on by default)\n" +
        "/sleep - put the assistant to sleep (your PCs disconnect), /wake - wake it up\n" +
        "/status - are your agents online?\n" +
        "/queue - texts waiting for your terminals (offline PC, open prompt...), with buttons to cancel them\n" +
        "/topics_reset - delete every topic I made here (with its messages) and start again from 🏠 Asistente\n" +
        "/help - this message";

    public const string TopicsHint = "Each project has its own topic: /panel, pick a PC, then a project.";

    public const string UnknownTopic = "This topic is not one of mine. Write in 🏠 Asistente, or open a project with /panel.";

    public const string AssistantTopicGreeting = "🏠 Write here to talk to your assistant (finances, notes, reminders, memory).";

    public const string AssistantTopicUnavailable = "I could not open the 🏠 Asistente topic. Is topic mode still on for the bot?";

    /// <summary>The answer to <c>/asistente</c> in topic mode: where the assistant's topic is.</summary>
    public static string AssistantTopicLink(string? url) =>
        url is null ? "🏠 Your assistant is in the 🏠 Asistente topic." : $"🏠 Your assistant is in its own topic: {url}";

    public const string RetiredTopic = "This topic is an old duplicate and no longer goes anywhere. /topics_reset deletes the old topics and starts again.";

    public const string ResetConfirmLabel = "✅ Borrar todo";
    public const string ResetCancelLabel = "❌ Cancelar";

    public const string TopicsResetQuestion =
        "♻️ Reset topics? I will delete every topic I made in this chat, with all its messages, and forget them. " +
        "Then I create 🏠 Asistente again; project topics come back when you open a project. Your notes, memory, " +
        "finances and conversations are not touched. These buttons expire in 2 minutes.";

    public const string TopicsResetUnavailable = "Topics are not available for this bot.";

    public const string TopicsResetStarted = "♻️ Resetting topics…";

    public const string TopicsResetCancelled = "Cancelled: the topics stay as they are.";

    public const string TopicsResetExpired = "That confirmation expired or was already used. Send /topics_reset again.";

    /// <summary>What the reset did, posted in the new 🏠 Asistente topic (or the chat itself when there is none).</summary>
    public static string TopicsResetDone(int deleted, int alreadyGone, int failed, bool assistantCreated)
    {
        var text = new StringBuilder($"♻️ Topics reset: {deleted} deleted");
        if (alreadyGone > 0)
        {
            text.Append($", {alreadyGone} already gone");
        }

        if (failed > 0)
        {
            text.Append($", {failed} could not be deleted (delete them by hand; I no longer use them)");
        }

        text.Append(". ");
        text.Append(assistantCreated
            ? "This is the new 🏠 Asistente topic. Open a project with /panel to get its topic back."
            : "Open a project with /panel to get its topic back.");
        return text.ToString();
    }

    public const string TopicUnavailable = "I could not open a topic for that project. Is topic mode still on for the bot?";

    public static string ProjectNotOpen(string title) => $"{title} is not open in a terminal tab on any online PC.";

    public static string PickProjectMachine(string title) => $"{title} is open on several PCs: pick the one your messages go to.";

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

    /// <summary>The user's switches when one is off, then <see cref="Status(AgentPresence, IReadOnlyList{MachinePresence})"/>.</summary>
    public static string Status(AgentPresence presence, IReadOnlyList<MachinePresence> machines, bool workEnabled, bool asleep) =>
        (asleep ? "😴 The assistant is asleep (/wake wakes it up).\n" : workEnabled ? string.Empty : "🔌 Work is off (/workon turns it on).\n")
        + Status(presence, machines);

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
