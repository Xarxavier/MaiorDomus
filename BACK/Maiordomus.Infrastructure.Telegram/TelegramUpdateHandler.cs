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
using Maiordomus.Application.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Telegram.Bot.Types.Enums;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// A message the bot received. <see cref="Text"/> is null for anything that is not text (photos, stickers...).
/// <see cref="IsPrivateChat"/> is false for groups, supergroups and channels, where anyone in the chat could
/// speak for the linked user. <see cref="ThreadId"/> is the topic it was written in (topic mode), else null.
/// <see cref="IsService"/> marks a service message (a topic created, renamed or closed, a message pinned...): nobody
/// wrote it, so it gets no reply. <see cref="TopicClosed"/> marks the service message of a topic being closed.
/// <see cref="Voice"/> is the voice note or audio file of a message that has one (its <see cref="Text"/> is null).
/// </summary>
public sealed record TelegramIncomingMessage(long ChatId, int MessageId, string? Text, bool IsPrivateChat, int? ThreadId = null, bool IsService = false,
    bool TopicClosed = false, TelegramVoice? Voice = null)
{
    /// <summary>Message types a person sends; everything else (topic and pin events, unknown types) is a service message.</summary>
    public static bool IsContent(MessageType type) => type is MessageType.Text or MessageType.Photo or MessageType.Audio or MessageType.Video
        or MessageType.Voice or MessageType.VideoNote or MessageType.Document or MessageType.Sticker or MessageType.Animation
        or MessageType.Contact or MessageType.Location or MessageType.Venue or MessageType.Poll or MessageType.Dice
        or MessageType.Story or MessageType.PaidMedia or MessageType.Checklist or MessageType.LivePhoto;
}

/// <summary>
/// A press on one of the bot's inline buttons. <see cref="Data"/> is untrusted: the client can send anything.
/// <see cref="ThreadId"/> is the topic of the message the button is on.
/// </summary>
public sealed record TelegramIncomingCallback(string Id, long ChatId, string? Data, bool IsPrivateChat, int? ThreadId = null);

/// <summary>
/// The user pressed Stop on a draft of the bot (<c>stopped_message_generation</c>). Untrusted: the draft id is only
/// acted on when it is the one the chat's working indicator shows.
/// </summary>
public sealed record TelegramGenerationStopped(long ChatId, int? ThreadId, long DraftId, bool IsPrivateChat);

/// <summary>
/// The bot's behavior for one incoming message or button press. Chat text is untrusted: it is stored and
/// relayed but never logged, and a chat that is not linked to a user, or is not a private chat, gets one
/// fixed reply and reaches nothing else. In Work mode plain text is typed into the selected terminal tab;
/// in Assistant mode it is queued for the agent's restricted Claude. While the assistant is asleep nothing
/// is queued or relayed: every message but <c>/wake</c>, <c>/status</c> and <c>/help</c> gets the asleep reply.
/// In topic mode (<see cref="TelegramTopics"/>) there are no modes: the topic a message is written in decides
/// where it goes, the assistant's topic or a project's terminal tab, and replies stay in that topic.
/// A voice note (or audio file) of a linked, awake user is transcribed by <see cref="TelegramVoiceNotes"/> off the
/// update path and then handled as if the user had typed its prefixed transcript.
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
    TelegramTopics? topics = null,
    TelegramWorkingIndicator? working = null,
    TelegramChatChannel? replies = null,
    TelegramBackgroundWork? background = null,
    TelegramVoiceNotes? voiceNotes = null,
    IServiceScopeFactory? scopes = null)
{
    /// <summary>The topic of the update being handled: the bot's replies go back to it. One handler per update.</summary>
    /// <summary>Reaction set on a message the assistant received (a standard Telegram reaction); Claude may replace it later.</summary>
    public const string ReceivedReaction = "👀";

    private int? _thread;

    /// <summary>What this update's eager ensure of the assistant's topic did: <c>/asistente</c> builds on it.</summary>
    private TopicCreation? _assistantTopic;

    public async Task HandleAsync(TelegramIncomingMessage message, CancellationToken ct)
    {
        _thread = message.ThreadId;
        if (message.IsService)
        {
            // Telegram reports topic and pin events as messages; answering them would only add noise to the chat.
            if (message is { TopicClosed: true, IsPrivateChat: true, ThreadId: { } closed })
            {
                await ReopenIfAssistantTopicAsync(message.ChatId, closed, ct);
            }

            return;
        }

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

        if (command == "/topics_reset")
        {
            await AskResetTopicsAsync(user, message.ChatId, ct);
            return;
        }

        // A sleeping user's updates create nothing; /wake creates the topic once the assistant is awake.
        var topicMode = topics is not null && await workspace.TopicModeAsync(ct);
        if (topicMode && !asleep)
        {
            await EnsureAssistantTopicAsync(user, message.ChatId, ct);
        }

        if (message.Voice is { } voice)
        {
            await VoiceAsync(message, voice, ct);
            return;
        }

        if (topicMode)
        {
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
            case "/queue":
                var (waiting, cancel) = await workspace.QueueAsync(user, ct);
                await ReplyAsync(message.ChatId, waiting, ct, cancel);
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
            case "/echo":
                await ReplyAsync(message.ChatId, await EchoAsync(user, argument, ct), ct);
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
    /// <summary>
    /// Stop pressed on a "Thinking…" draft: only in a private chat linked to a user, and only on the draft of the chat's
    /// running indicator for that user's prompt. The indicator stops and the relay is asked to cancel the prompt
    /// (it does only when that prompt is in flight on an agent that can cancel). Anything else is ignored silently.
    /// </summary>
    public async Task HandleGenerationStoppedAsync(TelegramGenerationStopped stopped, CancellationToken ct)
    {
        if (working is null || !stopped.IsPrivateChat)
        {
            return;
        }

        if ((await resolveChat.ExecuteAsync(ct, new ResolveTelegramChatRequest(stopped.ChatId))).UserId is not { } user
            || working.FindByDraft(stopped.ChatId, stopped.DraftId) is not { } running
            || running.UserId != user)
        {
            logger.LogInformation("Ignored a Stop on a draft of Telegram chat {ChatId}: no matching working indicator.", stopped.ChatId);
            return;
        }

        // Cancel first: the cancel frame is what matters; the indicator (bounded, never throwing) ends right after,
        // whether or not the agent could cancel, so the stopped draft is not shown again.
        bool cancelled;
        try
        {
            cancelled = await relay.CancelPromptAsync(user, running.PromptId, ct);
        }
        finally
        {
            await working.StopAsync(stopped.ChatId, running.PromptId);
        }

        logger.LogInformation("Stop pressed for prompt {PromptId} of user {UserId}; cancel {Outcome}.", running.PromptId, user, cancelled ? "sent" : "not possible");
    }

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
            case TelegramCallbackAction.ResetTopics:
                if (topics is null || !topics.TryConfirmReset(user, data.ActionKey!))
                {
                    return TelegramBotTexts.TopicsResetExpired;
                }

                then(() => ResetTopicsAsync(user, chatId, ct));
                return TelegramBotTexts.TopicsResetStarted;
            case TelegramCallbackAction.CancelResetTopics:
                topics?.CancelReset(user, data.ActionKey!);
                return TelegramBotTexts.TopicsResetCancelled;
            case TelegramCallbackAction.CancelDelivery:
                return await workspace.CancelDeliveryAsync(user, data.DeliveryId!.Value, ct);
            case TelegramCallbackAction.ResendDelivery:
                return await workspace.ResendDeliveryAsync(user, data.DeliveryId!.Value, ct);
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

    /// <summary><c>/topics_reset</c>: nothing happens before the user confirms with the buttons, which expire.</summary>
    private async Task AskResetTopicsAsync(Guid user, long chatId, CancellationToken ct)
    {
        if (topics is null)
        {
            await ReplyAsync(chatId, TelegramBotTexts.TopicsResetUnavailable, ct);
            return;
        }

        var key = topics.RequestReset(user);
        await ReplyAsync(chatId, TelegramBotTexts.TopicsResetQuestion, ct, new TelegramKeyboard(
        [[
            new TelegramButton(TelegramBotTexts.ResetConfirmLabel, TelegramCallbacks.ResetTopics(key)),
            new TelegramButton(TelegramBotTexts.ResetCancelLabel, TelegramCallbacks.CancelResetTopics(key)),
        ]]));
    }

    /// <summary>
    /// The confirmed reset, after the press is answered. The topic the buttons were in is deleted with the rest, so the
    /// outcome goes to the new assistant's topic, or to the chat itself when there is none.
    /// </summary>
    private async Task ResetTopicsAsync(Guid user, long chatId, CancellationToken ct)
    {
        var result = await topics!.ResetAsync(user, chatId, recreateAssistant: await workspace.TopicModeAsync(ct), ct);
        workspace.ForgetOpenedTopic(user);
        var text = TelegramBotTexts.TopicsResetDone(result.Deleted, result.AlreadyGone, result.Failed, result.Assistant is not null);
        if (result.Assistant is not null)
        {
            await topics.SendToAssistantAsync(user, chatId, text, null, ct);
        }
        else
        {
            await telegram.SendMessageAsync(chatId, text, ct);
        }
    }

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

    /// <summary>
    /// A voice note of a linked, awake user. Refused at once when transcription is off, the note is over the caps, the
    /// chat is over its rate limit or already has too many waiting, or the server's transcription queue is full. Otherwise it is transcribed off the update path (it takes seconds to minutes,
    /// and updates are handled one at a time for every user), then its prompt goes through <see cref="HandleAsync"/>
    /// in a fresh scope, as typed text would: stored and relayed (or queued while the agent is offline), or typed into a
    /// tab in Work mode, with the link, sleep and topic checks made again at that moment.
    /// </summary>
    private async Task VoiceAsync(TelegramIncomingMessage message, TelegramVoice voice, CancellationToken ct)
    {
        if (voiceNotes is not { Enabled: true })
        {
            await ReplyAsync(message.ChatId, TelegramBotTexts.VoiceNotDelivered(ErrorCodes.TranscriptionDisabled), ct);
            return;
        }

        if (TelegramVoiceNotes.Refusal(voice) is { } refusal)
        {
            await ReplyAsync(message.ChatId, TelegramBotTexts.VoiceNotDelivered(refusal), ct);
            return;
        }

        // The turn is taken here, on the update path, so a chat's voice notes reach the assistant in the order they came.
        // Refused here (rate limit, too many waiting, the server's queue full) before anything is downloaded.
        if (voiceNotes.TryReserve(message.ChatId, out var refused) is not { } turn)
        {
            await ReplyAsync(message.ChatId, refused!, ct);
            return;
        }

        var transcribed = message with { Voice = null };
        if (background is not null && scopes is not null)
        {
            background.Run(() => voiceNotes.ProcessAsync(turn, message, voice, async (prompt, token) =>
            {
                // This handler's scope ends with the update: the prompt is handled by a handler of its own.
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<TelegramUpdateHandler>().HandleAsync(transcribed with { Text = prompt }, token);
            }, CancellationToken.None)); // Not the update's token: the voice notes stop with the host (TelegramVoiceNotes.StopAsync).
            return;
        }

        await voiceNotes.ProcessAsync(turn, message, voice, (prompt, token) => HandleAsync(transcribed with { Text = prompt }, token), ct);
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

        // The agent is woken (or the user told it is offline) first: the receipt reaction is a courtesy and must
        // never delay or skip either.
        if (!await relay.PromptQueuedAsync(user, ct))
        {
            await ReplyAsync(message.ChatId, TelegramBotTexts.Offline, ct);
        }
        else if (received.Ahead > 0)
        {
            // It waits behind another prompt of the user: said once, where its reply will go. Off the update path, so a
            // slow Telegram never holds the next update (or this message's reaction) up.
            if (background is not null)
            {
                var chat = message.ChatId;
                background.Run(() => NoticeQueuedAsync(chat, CancellationToken.None));
            }
            else
            {
                await NoticeQueuedAsync(message.ChatId, ct);
            }
        }

        await ReactReceivedAsync(message, ct);
    }

    /// <summary>
    /// Tells the user the message waits its turn, through the same path as the assistant's replies (the assistant topic
    /// in topic mode); a courtesy, so a failure is only logged.
    /// </summary>
    private async Task NoticeQueuedAsync(long chatId, CancellationToken ct)
    {
        try
        {
            if (replies is not null)
            {
                await replies.SendAsync(chatId.ToString(CultureInfo.InvariantCulture), TelegramBotTexts.Queued, ct);
                return;
            }

            await ReplyAsync(chatId, TelegramBotTexts.Queued, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Telling Telegram chat {ChatId} that a message is queued failed.", chatId);
        }
    }

    /// <summary>
    /// Marks the user's message as received (<see cref="ReceivedReaction"/>); a courtesy, so a failure (a timeout
    /// included) is only logged.
    /// </summary>
    private async Task ReactReceivedAsync(TelegramIncomingMessage message, CancellationToken ct)
    {
        try
        {
            await telegram.SetReactionAsync(message.ChatId, message.MessageId, ReceivedReaction, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Reacting on received Telegram message {MessageId} in chat {ChatId} failed.", message.MessageId, message.ChatId);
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
            case "/queue":
                var (waiting, cancel) = await workspace.QueueAsync(user, ct);
                await ReplyAsync(chatId, waiting, ct, cancel);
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
            case "/echo":
                await ReplyAsync(chatId, await EchoAsync(user, argument, ct), ct);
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
        if (topic is { Key: not WorkspaceProjects.AssistantKey } project && !WorkspaceProjects.IsRetired(project.Key))
        {
            await HandleInProjectTopicAsync(user, chatId, project, command, argument, message.Text!, ct);
            return;
        }

        if (topic is not null && WorkspaceProjects.IsRetired(topic.Key))
        {
            // A duplicate retired by migration 0.0.11: kept only so /topics_reset can delete it.
            await ReplyAsync(chatId, TelegramBotTexts.RetiredTopic, ct);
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
            _assistantTopic = await topics!.EnsureAssistantAliveAsync(user, chatId, force: false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Ensuring the assistant topic in chat {ChatId} failed.", chatId);
        }
    }

    /// <summary>
    /// A topic was closed: when it is the assistant's (of an awake user, in topic mode) it is reopened at once, so the
    /// user can always write there. Any other topic stays closed. A failure is only logged.
    /// </summary>
    private async Task ReopenIfAssistantTopicAsync(long chatId, int threadId, CancellationToken ct)
    {
        try
        {
            if (topics is null || !await workspace.TopicModeAsync(ct)
                || (await resolveChat.ExecuteAsync(ct, new ResolveTelegramChatRequest(chatId))).UserId is not { } user
                || await workspace.IsAsleepAsync(user, ct)
                || await topics.FindByThreadAsync(user, chatId, threadId, ct) is not { Key: WorkspaceProjects.AssistantKey })
            {
                return;
            }

            await topics.EnsureAssistantAliveAsync(user, chatId, force: true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reopening the assistant topic in chat {ChatId} failed.", chatId);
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
        // The eager ensure of this update just created it or failed to: no second createForumTopic. Otherwise the stored
        // topic is checked now, whatever the interval, so the link never points at a deleted or closed topic.
        var ensured = _assistantTopic is { Attempted: true }
            ? _assistantTopic
            : await topics!.EnsureAssistantAliveAsync(user, chatId, force: true, ct);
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

    /// <summary><c>/echo on</c>, <c>/echo off</c>, or <c>/echo</c> alone to see the setting.</summary>
    private Task<string> EchoAsync(Guid user, string? argument, CancellationToken ct) => argument?.ToLowerInvariant() switch
    {
        "on" => workspace.SetEchoPromptsAsync(user, enabled: true, ct),
        "off" => workspace.SetEchoPromptsAsync(user, enabled: false, ct),
        null => workspace.EchoStatusAsync(user, ct),
        _ => Task.FromResult(TelegramBotTexts.EchoUsage),
    };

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
