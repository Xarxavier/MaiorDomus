using System.Globalization;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Features.Terminal;
using Maiordomus.Application.Features.Telegram.GetTelegramTopics;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Maiordomus.Application.Features.Workspace;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// A message the bot received. <see cref="Text"/> is null for anything that is not text (photos, stickers...).
/// <see cref="IsPrivateChat"/> is false for groups, supergroups and channels, where anyone in the chat could
/// speak for the linked user. <see cref="ThreadId"/> is the topic it was written in (topic mode), else null.
/// </summary>
public sealed record TelegramIncomingMessage(long ChatId, int MessageId, string? Text, bool IsPrivateChat, int? ThreadId = null);

/// <summary>
/// A press on one of the bot's inline buttons. <see cref="Data"/> is untrusted: the client can send anything.
/// <see cref="ThreadId"/> is the topic of the message the button is on.
/// </summary>
public sealed record TelegramIncomingCallback(string Id, long ChatId, string? Data, bool IsPrivateChat, int? ThreadId = null);

/// <summary>
/// The bot's behavior for one incoming message or button press. Chat text is untrusted: it is stored and
/// relayed but never logged, and a chat that is not linked to a user, or is not a private chat, gets one
/// fixed reply and reaches nothing else. In Work mode plain text is typed into the selected terminal tab;
/// in Assistant mode it is queued for the agent's restricted Claude. While the assistant is asleep nothing
/// is queued or relayed: every message but <c>/wake</c>, <c>/status</c> and <c>/help</c> gets the asleep reply.
/// In topic mode (<see cref="TelegramTopics"/>) there are no modes: the topic a message is written in decides
/// where it goes, the assistant's topic or a project's terminal tab, and replies stay in that topic.
/// </summary>
public sealed class TelegramUpdateHandler(
    IResolveTelegramChatHandler resolveChat,
    ILinkTelegramChatHandler linkChat,
    IReceiveInboundMessageHandler receiveMessage,
    IResetConversationHandler resetConversation,
    IAgentRelay relay,
    ITelegramApi telegram,
    TelegramWorkspace workspace,
    TerminalActions terminalActions,
    IOptions<AppOptions> appOptions,
    ILogger<TelegramUpdateHandler> logger,
    TelegramTopics? topics = null)
{
    /// <summary>The topic of the update being handled: the bot's replies go back to it. One handler per update.</summary>
    private int? _thread;

    /// <summary>What this update's eager ensure of the assistant's topic did: <c>/asistente</c> builds on it.</summary>
    private TopicCreation? _assistantTopic;

    public async Task HandleAsync(TelegramIncomingMessage message, CancellationToken ct)
    {
        _thread = message.ThreadId;
        if (!message.IsPrivateChat)
        {
            // In a group anyone could send "/start <code>" or speak for a linked user, so nothing from a
            // non-private chat is trusted: one fixed reply, no linking, no lookup, no relay.
            logger.LogInformation("Ignored a Telegram message from non-private chat {ChatId}.", message.ChatId);
            await ReplyAsync(message.ChatId, TelegramBotTexts.PrivateChatOnly, ct);
            return;
        }

        var publicBaseUrl = appOptions.Value.PublicBaseUrl;
        var (command, argument) = ParseCommand(message.Text);

        if (command == "/start" && argument is not null)
        {
            var linked = await linkChat.ExecuteAsync(ct, new LinkTelegramChatRequest(message.ChatId, argument));
            logger.LogInformation("Telegram link attempt from chat {ChatId}: {Outcome}.", message.ChatId, linked.Linked ? "linked" : "rejected");
            await ReplyAsync(message.ChatId, linked.Linked ? TelegramBotTexts.Linked : TelegramBotTexts.InvalidLinkCode(publicBaseUrl), ct);
            if (linked.Linked && (await resolveChat.ExecuteAsync(ct, new ResolveTelegramChatRequest(message.ChatId))).UserId is { } linkedUser
                && topics is not null && await workspace.TopicModeAsync(ct) && !await workspace.IsAsleepAsync(linkedUser, ct))
            {
                await EnsureAssistantTopicAsync(linkedUser, message.ChatId, ct);
            }

            return;
        }

        var userId = (await resolveChat.ExecuteAsync(ct, new ResolveTelegramChatRequest(message.ChatId))).UserId;
        if (userId is not { } user)
        {
            await ReplyAsync(message.ChatId, TelegramBotTexts.NotLinked(publicBaseUrl), ct);
            return;
        }

        var asleep = await workspace.IsAsleepAsync(user, ct);
        if (asleep && command is not ("/wake" or "/status" or "/help"))
        {
            await ReplyAsync(message.ChatId, TelegramBotTexts.Asleep, ct);
            return;
        }

        // A sleeping user's updates create nothing; /wake creates the topic once the assistant is awake.
        if (topics is not null && await workspace.TopicModeAsync(ct))
        {
            if (!asleep)
            {
                await EnsureAssistantTopicAsync(user, message.ChatId, ct);
            }

            await HandleInTopicAsync(user, message, command, argument, ct);
            return;
        }

        switch (command)
        {
            case null when message.Text is null:
                await ReplyAsync(message.ChatId, TelegramBotTexts.OnlyText, ct);
                return;
            case null:
                await TextAsync(user, message, message.Text, ct);
                return;
            case "/new":
                await NewConversationAsync(user, message.ChatId, ct);
                return;
            case "/clear":
                if ((await workspace.ViewAsync(user, ct)).Mode == WorkspaceMode.Work)
                {
                    await ReplyAsync(message.ChatId, await workspace.ClearTabAsync(user, ct), ct);
                }
                else
                {
                    await NewConversationAsync(user, message.ChatId, ct);
                }

                return;
            case "/status":
                var status = await workspace.ViewAsync(user, ct);
                await ReplyAsync(message.ChatId, TelegramBotTexts.Status(relay.GetPresence(user), relay.GetMachines(user), status.WorkEnabled, status.Asleep), ct);
                return;
            case "/panel" or "/pcs" or "/tabs":
                await workspace.SendDashboardAsync(user, message.ChatId, ct);
                return;
            case "/pc" when argument is not null:
                await ReplyAsync(message.ChatId, await SelectMachineByNameAsync(user, argument, ct), ct);
                return;
            case "/pc":
                await workspace.SendDashboardAsync(user, message.ChatId, ct);
                return;
            case "/tab" when argument is not null:
                var (reply, selected) = await SelectTabByNameAsync(user, argument, ct);
                await ReplyAsync(message.ChatId, reply, ct);
                if (selected is var (machine, tab))
                {
                    workspace.ShowLastTabReplyLater(user, message.ChatId, machine.Name, tab);
                }

                return;
            case "/tab":
                await workspace.SendDashboardAsync(user, message.ChatId, ct);
                return;
            case "/work":
                await ReplyAsync(message.ChatId, await workspace.SetModeAsync(user, WorkspaceMode.Work, ct), ct);
                return;
            case "/home" or "/asistente" or "/assistant":
                await HomeAsync(user, message.ChatId, ct);
                return;
            case "/workoff":
                await ReplyAsync(message.ChatId, await workspace.SetWorkEnabledAsync(user, enabled: false, ct), ct);
                return;
            case "/workon":
                await ReplyAsync(message.ChatId, await workspace.SetWorkEnabledAsync(user, enabled: true, ct), ct);
                return;
            case "/sleep":
                await ReplyAsync(message.ChatId, await workspace.SleepAsync(user, ct), ct);
                return;
            case "/wake":
                await ReplyAsync(message.ChatId, await workspace.WakeAsync(user, ct), ct);
                return;
            case "/help":
                await ReplyAsync(message.ChatId, TelegramBotTexts.Help, ct);
                return;
            default:
                // In Work mode other slash commands belong to the Claude in the tab (/compact, /model...).
                if ((await workspace.ViewAsync(user, ct)).Mode == WorkspaceMode.Work)
                {
                    await TextAsync(user, message, message.Text!, ct);
                    return;
                }

                await ReplyAsync(message.ChatId, TelegramBotTexts.Help, ct);
                return;
        }
    }

    /// <summary>
    /// A button press. It is always answered (or the client keeps spinning); what it does is resolved
    /// against the pressing chat's own user, whatever the data says.
    /// </summary>
    public async Task HandleCallbackAsync(TelegramIncomingCallback callback, CancellationToken ct)
    {
        _thread = callback.ThreadId;
        if (!callback.IsPrivateChat)
        {
            await telegram.AnswerCallbackAsync(callback.Id, TelegramBotTexts.PrivateChatOnly, ct);
            return;
        }

        var userId = (await resolveChat.ExecuteAsync(ct, new ResolveTelegramChatRequest(callback.ChatId))).UserId;
        if (userId is not { } user)
        {
            await telegram.AnswerCallbackAsync(callback.Id, TelegramBotTexts.NotLinked(appOptions.Value.PublicBaseUrl), ct);
            return;
        }

        var data = TelegramCallbacks.Parse(callback.Data);
        var asleep = await workspace.IsAsleepAsync(user, ct);
        if (asleep && data is not null && data.Action != TelegramCallbackAction.Refresh)
        {
            await telegram.AnswerCallbackAsync(callback.Id, TelegramBotTexts.Asleep, ct);
            return;
        }

        Func<Task>? then = null;
        var answer = data is null ? TelegramBotTexts.UnknownButton : await ApplyAsync(user, callback.ChatId, data, followUp => then = followUp, ct);
        await telegram.AnswerCallbackAsync(callback.Id, answer, ct);

        // After the answer, so the button stops spinning without waiting for Telegram to create a topic.
        if (!asleep && topics is not null && await workspace.TopicModeAsync(ct))
        {
            await EnsureAssistantTopicAsync(user, callback.ChatId, ct);
        }
        if (then is not null)
        {
            await then();
        }
    }

    /// <summary>
    /// Applies a button press and returns the short answer shown on the button. What the chat should show
    /// after that answer (a previous reply) goes to <paramref name="then"/>, run once the press is answered.
    /// </summary>
    private async Task<string?> ApplyAsync(Guid user, long chatId, TelegramCallbackData data, Action<Func<Task>> then, CancellationToken ct)
    {
        switch (data.Action)
        {
            case TelegramCallbackAction.Work:
                return await workspace.SetModeAsync(user, WorkspaceMode.Work, ct);
            case TelegramCallbackAction.Home:
                var wasWorking = (await workspace.ViewAsync(user, ct)).Mode == WorkspaceMode.Work;
                var home = await workspace.SetModeAsync(user, WorkspaceMode.Assistant, ct);
                if (wasWorking)
                {
                    then(() => workspace.ShowLastAssistantReplyAsync(user, chatId, ct));
                }

                return home;
            case TelegramCallbackAction.Refresh:
                _ = workspace.RefreshAsync(user);
                return null;
            case TelegramCallbackAction.Clear:
                if ((await workspace.ViewAsync(user, ct)).Mode == WorkspaceMode.Work)
                {
                    return await workspace.ClearTabAsync(user, ct);
                }

                await NewConversationAsync(user, chatId: null, ct);
                return TelegramBotTexts.NewConversation;
            case TelegramCallbackAction.SelectMachine:
                return workspace.FindMachine(user, data.MachineKey!) is { } machine
                    ? await workspace.SelectMachineAsync(user, machine, ct)
                    : TelegramBotTexts.UnknownPc;
            case TelegramCallbackAction.SelectTab:
                var view = await workspace.ViewAsync(user, ct);
                if (!view.WorkEnabled)
                {
                    return TelegramBotTexts.WorkIsOff;
                }

                if (view.Machine is not { } current || TelegramWorkspace.FindTab(current, data.TabKey!) is not { } tab)
                {
                    return TelegramBotTexts.UnknownTab;
                }

                ShowLastTabReply(then, user, chatId, current, tab);
                return await workspace.SelectTabAsync(user, current, tab, ct);
            case TelegramCallbackAction.OpenProject:
                if (!await workspace.TopicModeAsync(ct))
                {
                    return TelegramBotTexts.UnknownButton;
                }

                return workspace.FindMachine(user, data.MachineKey!) is { } projectMachine && TelegramWorkspace.FindProject(projectMachine, data.ProjectKey!) is { } project
                    ? await workspace.OpenProjectAsync(user, chatId, projectMachine, project, ct)
                    : TelegramBotTexts.UnknownTab;
            case TelegramCallbackAction.SwitchMachine:
                if (!await workspace.TopicModeAsync(ct))
                {
                    return TelegramBotTexts.UnknownButton;
                }

                return await workspace.FindTopicAsync(user, chatId, data.ProjectKey!, ct) is { } switched && workspace.FindMachine(user, data.MachineKey!) is { } to
                    ? await workspace.SwitchProjectMachineAsync(user, chatId, switched, to, ct)
                    : TelegramBotTexts.UnknownPc;
            case TelegramCallbackAction.ConfirmAction or TelegramCallbackAction.CancelAction:
                // Runs in the background (a clone can take minutes); its result is posted to the chat.
                return terminalActions.Decide(user, data.ActionKey!, data.Action == TelegramCallbackAction.ConfirmAction).Text;
            case TelegramCallbackAction.GoTo or TelegramCallbackAction.Answer:
                if (!(await workspace.ViewAsync(user, ct)).WorkEnabled)
                {
                    return TelegramBotTexts.WorkIsOff;
                }

                if (workspace.FindMachine(user, data.MachineKey!) is not { } target || TelegramWorkspace.FindTab(target, data.TabKey!) is not { } targetTab)
                {
                    return TelegramBotTexts.UnknownTab;
                }

                if (data.Action == TelegramCallbackAction.Answer)
                {
                    return await workspace.AnswerAsync(user, target, targetTab, data.Choice!, ct);
                }

                ShowLastTabReply(then, user, chatId, target, targetTab);
                return await workspace.GoToAsync(user, target, targetTab, ct);
            default:
                return TelegramBotTexts.UnknownButton;
        }
    }

    /// <summary>Once the press is answered, the tab's last reply follows in the chat, without holding up other updates.</summary>
    private void ShowLastTabReply(Action<Func<Task>> then, Guid user, long chatId, MachinePresence machine, BridgeTab tab) =>
        then(() =>
        {
            workspace.ShowLastTabReplyLater(user, chatId, machine.Name, tab);
            return Task.CompletedTask;
        });

    /// <summary>Back to the assistant; coming from Work mode, the assistant's last reply is shown again.</summary>
    private async Task HomeAsync(Guid user, long chatId, CancellationToken ct)
    {
        var wasWorking = (await workspace.ViewAsync(user, ct)).Mode == WorkspaceMode.Work;
        await ReplyAsync(chatId, await workspace.SetModeAsync(user, WorkspaceMode.Assistant, ct), ct);
        if (wasWorking)
        {
            await workspace.ShowLastAssistantReplyAsync(user, chatId, ct);
        }
    }

    private async Task<string> SelectMachineByNameAsync(Guid user, string name, CancellationToken ct) =>
        relay.GetMachines(user).FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)) is { } machine
            ? await workspace.SelectMachineAsync(user, machine, ct)
            : TelegramBotTexts.UnknownPc;

    /// <summary>
    /// <c>/tab 2</c> picks the second tab as the dashboard lists it; otherwise the title, exact first, then prefix.
    /// Returns the reply and, when a tab was selected, which one.
    /// </summary>
    private async Task<(string Reply, (MachinePresence Machine, BridgeTab Tab)? Selected)> SelectTabByNameAsync(Guid user, string argument, CancellationToken ct)
    {
        var view = await workspace.ViewAsync(user, ct);
        if (!view.WorkEnabled)
        {
            return (TelegramBotTexts.WorkIsOff, null);
        }

        if (view.Machine is not { BridgeAvailable: true } machine)
        {
            return (TelegramBotTexts.WorkUnavailable, null);
        }

        var tabs = machine.Tabs;
        var tab = int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index >= 1 && index <= tabs.Count
            ? tabs[index - 1]
            : tabs.FirstOrDefault(t => string.Equals(TelegramDashboard.TitleOf(t), argument, StringComparison.OrdinalIgnoreCase))
              ?? tabs.FirstOrDefault(t => TelegramDashboard.TitleOf(t).StartsWith(argument, StringComparison.OrdinalIgnoreCase));
        return tab is null ? (TelegramBotTexts.UnknownTab, null) : (await workspace.SelectTabAsync(user, machine, tab, ct), (machine, tab));
    }

    private async Task TextAsync(Guid user, TelegramIncomingMessage message, string text, CancellationToken ct)
    {
        if ((await workspace.ViewAsync(user, ct)).Mode == WorkspaceMode.Work)
        {
            // Work-mode text is typed into the user's own terminal and not stored: it is not a prompt for the assistant.
            if (await workspace.SendTextAsync(user, text, ct) is { } problem)
            {
                await ReplyAsync(message.ChatId, problem, ct);
            }

            return;
        }

        await RelayAsync(user, message, text, ct);
    }

    private async Task NewConversationAsync(Guid user, long? chatId, CancellationToken ct)
    {
        var reset = await resetConversation.ExecuteAsync(ct, new ResetConversationRequest(user, ConversationChannels.Telegram));
        if (reset.ConversationId is { } conversationId)
        {
            await relay.ResetAsync(user, conversationId, ct);
        }

        if (chatId is { } chat)
        {
            await ReplyAsync(chat, TelegramBotTexts.NewConversation, ct);
        }
    }

    private async Task RelayAsync(Guid user, TelegramIncomingMessage message, string text, CancellationToken ct)
    {
        var chatId = message.ChatId.ToString(CultureInfo.InvariantCulture);
        // Telegram message ids are unique per chat only, so the chat id makes them unique per channel.
        var received = await receiveMessage.ExecuteAsync(ct, new ReceiveInboundMessageRequest(
            user, ConversationChannels.Telegram, chatId, $"{chatId}:{message.MessageId}", text));
        if (received.Duplicate)
        {
            logger.LogInformation("Ignored a repeated Telegram message {MessageId} from chat {ChatId}.", message.MessageId, message.ChatId);
            return;
        }

        if (!await relay.PromptQueuedAsync(user, ct))
        {
            await ReplyAsync(message.ChatId, TelegramBotTexts.Offline, ct);
        }
    }

    /// <summary>
    /// Topic mode. Commands about the whole bot work in every topic; the rest depends on the topic: in a project's
    /// topic text (and any other slash command) is typed into its tab, elsewhere it goes to the assistant.
    /// </summary>
    private async Task HandleInTopicAsync(Guid user, TelegramIncomingMessage message, string? command, string? argument, CancellationToken ct)
    {
        var chatId = message.ChatId;
        switch (command)
        {
            case "/status":
                var status = await workspace.ViewAsync(user, ct);
                await ReplyAsync(chatId, TelegramBotTexts.Status(relay.GetPresence(user), relay.GetMachines(user), status.WorkEnabled, status.Asleep), ct);
                return;
            case "/panel" or "/pcs" or "/tabs":
                await workspace.SendDashboardAsync(user, chatId, ct, _thread);
                return;
            case "/workoff":
                await ReplyAsync(chatId, await workspace.SetWorkEnabledAsync(user, enabled: false, ct), ct);
                return;
            case "/workon":
                await ReplyAsync(chatId, await workspace.SetWorkEnabledAsync(user, enabled: true, ct), ct);
                return;
            case "/sleep":
                await ReplyAsync(chatId, await workspace.SleepAsync(user, ct), ct);
                return;
            case "/wake":
                await ReplyAsync(chatId, await workspace.WakeAsync(user, ct), ct);
                await EnsureAssistantTopicAsync(user, chatId, ct);
                return;
            case "/help":
                await ReplyAsync(chatId, TelegramBotTexts.TopicsHelp, ct);
                return;
            case "/asistente" or "/assistant":
                await PointToAssistantTopicAsync(user, chatId, ct);
                return;
            case null when message.Text is null:
                await ReplyAsync(chatId, TelegramBotTexts.OnlyText, ct);
                return;
        }

        var topic = message.ThreadId is { } thread ? await topics!.FindByThreadAsync(user, chatId, thread, ct) : null;
        if (topic is { Key: not WorkspaceProjects.AssistantKey } project)
        {
            await HandleInProjectTopicAsync(user, chatId, project, command, argument, message.Text!, ct);
            return;
        }

        if (message.ThreadId is not null && topic is null)
        {
            // A topic the user made: it belongs to nothing, so nothing written there is sent anywhere.
            await ReplyAsync(chatId, TelegramBotTexts.UnknownTopic, ct);
            return;
        }

        switch (command)
        {
            case null:
                await RelayAsync(user, message, message.Text!, ct);
                return;
            case "/new" or "/clear":
                await NewConversationAsync(user, chatId, ct);
                return;
            case "/work" or "/home" or "/tab" or "/pc":
                await ReplyAsync(chatId, TelegramBotTexts.TopicsHint, ct);
                return;
            default:
                await ReplyAsync(chatId, TelegramBotTexts.TopicsHelp, ct);
                return;
        }
    }

    /// <summary>
    /// Topic mode, an awake user: makes sure there is an assistant's topic to write to. Cheap once it is stored (no
    /// Telegram call) and skipped for a while after a failed creation. A failure never stops the update.
    /// </summary>
    private async Task EnsureAssistantTopicAsync(Guid user, long chatId, CancellationToken ct)
    {
        try
        {
            _assistantTopic = await topics!.EnsureAssistantAsync(user, chatId, eager: true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Ensuring the assistant topic in chat {ChatId} failed.", chatId);
        }
    }

    /// <summary>
    /// <c>/asistente</c> in topic mode, from any topic: replies once, with a link to the assistant's topic. A topic
    /// created by this update (here with no failure cooldown) gets a greeting, which brings it up in the chat list.
    /// </summary>
    private async Task PointToAssistantTopicAsync(Guid user, long chatId, CancellationToken ct)
    {
        string reply;
        try
        {
            reply = await AssistantTopicLinkAsync(user, chatId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Opening the assistant topic in chat {ChatId} failed.", chatId);
            reply = TelegramBotTexts.AssistantTopicUnavailable;
        }

        await ReplyAsync(chatId, reply, ct);
    }

    private async Task<string> AssistantTopicLinkAsync(Guid user, long chatId, CancellationToken ct)
    {
        // The eager ensure of this update already found, created or failed to create it: no second createForumTopic.
        var ensured = _assistantTopic is { Topic: not null } or { Attempted: true }
            ? _assistantTopic
            : await topics!.EnsureAssistantAsync(user, chatId, eager: false, ct);
        if (ensured.Topic is not { } topic)
        {
            return TelegramBotTexts.AssistantTopicUnavailable;
        }

        if (ensured.Created)
        {
            // Into the new topic; should it be gone already, it is created once more and the link follows it.
            await topics!.SendToAssistantAsync(user, chatId, TelegramBotTexts.AssistantTopicGreeting, null, ct);
            topic = await topics.FindAsync(user, chatId, WorkspaceProjects.AssistantKey, ct) ?? topic;
        }

        return TelegramBotTexts.AssistantTopicLink(await topics!.LinkAsync(topic.ThreadId, ct));
    }

    private async Task HandleInProjectTopicAsync(Guid user, long chatId, TelegramTopicItem topic, string? command, string? argument, string text, CancellationToken ct)
    {
        switch (command)
        {
            case "/pc" when argument is not null:
                var machine = relay.GetMachines(user).FirstOrDefault(m => string.Equals(m.Name, argument, StringComparison.OrdinalIgnoreCase));
                await ReplyAsync(chatId, machine is null ? TelegramBotTexts.UnknownPc : await workspace.SwitchProjectMachineAsync(user, chatId, topic, machine, ct), ct);
                return;
            case "/pc":
                var (machines, keyboard) = workspace.ProjectMachines(user, topic);
                await ReplyAsync(chatId, machines, ct, keyboard);
                return;
            case "/clear":
                var (cleared, pick) = await workspace.ClearProjectAsync(user, chatId, topic, ct);
                await ReplyAsync(chatId, cleared, ct, pick);
                return;
            default:
                // Plain text and other slash commands (/compact, /model...) belong to the Claude in the tab.
                var (problem, buttons) = await workspace.SendToProjectAsync(user, chatId, topic, text, ct);
                if (problem is not null)
                {
                    await ReplyAsync(chatId, problem, ct, buttons);
                }

                return;
        }
    }

    /// <summary>Replies in the topic the update came from (none outside topic mode); the last chunk carries the buttons.</summary>
    private async Task ReplyAsync(long chatId, string text, CancellationToken ct, TelegramKeyboard? keyboard = null)
    {
        var chunks = TelegramText.Split(text);
        for (var i = 0; i < chunks.Count; i++)
        {
            var buttons = i == chunks.Count - 1 ? keyboard : null;
            if (_thread is null && buttons is null)
            {
                await telegram.SendMessageAsync(chatId, chunks[i], ct);
            }
            else
            {
                await telegram.SendMessageAsync(chatId, _thread, chunks[i], buttons, ct);
            }
        }
    }

    /// <summary>
    /// "/cmd@BotName arg" → ("/cmd", "arg"). Plain text yields no command. The argument is null when empty.
    /// </summary>
    private static (string? Command, string? Argument) ParseCommand(string? text)
    {
        var trimmed = text?.Trim();
        if (trimmed is null || !trimmed.StartsWith('/'))
        {
            return (null, null);
        }

        var space = trimmed.IndexOfAny([' ', '\n', '\t']);
        var head = space < 0 ? trimmed : trimmed[..space];
        var argument = space < 0 ? null : trimmed[(space + 1)..].Trim();
        var mention = head.IndexOf('@');
        var command = (mention < 0 ? head : head[..mention]).ToLowerInvariant();
        return (command, string.IsNullOrEmpty(argument) ? null : argument);
    }
}
