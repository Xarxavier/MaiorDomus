using System.Collections.Concurrent;
using System.Globalization;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.GetLastReply;
using Maiordomus.Application.Features.Telegram.GetTelegramChat;
using Maiordomus.Application.Features.Telegram.GetTelegramTopics;
using Maiordomus.Application.Features.Telegram.SetDashboardMessage;
using Maiordomus.Application.Features.Terminal;
using Maiordomus.Application.Features.Workspace;
using Maiordomus.Application.Features.Workspace.GetSelection;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Maiordomus.Application.Features.Workspace.SetAsleep;
using Maiordomus.Application.Features.Workspace.SetEchoPrompts;
using Maiordomus.Application.Features.Workspace.SetWorkEnabled;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// The Telegram side of modes, machines and terminal tabs: keeps each user's pinned dashboard up to
/// date, applies what the user picks (from commands or buttons) and shows what the terminals report.
/// A singleton, because the dashboard edits are rate-limited per user across all updates; it opens a
/// scope for every database access. Every machine and tab is looked up in the user's own list from
/// <see cref="IAgentRelay.GetMachines"/>, so nothing from chat can reach another user's machine.
/// Text for a tab always goes through the delivery outbox (<see cref="TerminalOutbox"/>): it is stored first and typed
/// in when the tab can take it, and this class shows the user where each waiting text stands (<see cref="ITerminalDeliveryNotices"/>).
/// </summary>
public sealed class TelegramWorkspace(
    ITelegramApi telegram,
    IAgentRelay relay,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<TelegramWorkspace> logger,
    TelegramBackgroundWork? background = null,
    TelegramTopics? topics = null,
    TerminalOutbox? outbox = null) : IWorkspaceEvents, ITerminalDeliveryNotices
{
    /// <summary>Telegram allows about one edit per second per chat; faster changes are folded into the next edit.</summary>
    public static readonly TimeSpan MinEditInterval = TimeSpan.FromSeconds(1);

    /// <summary>At most this many prompts typed at the computer are echoed per tab within <see cref="EchoWindow"/>; the rest only get their reply.</summary>
    public const int MaxEchoesPerTab = 6;

    public static readonly TimeSpan EchoWindow = TimeSpan.FromMinutes(1);

    /// <summary>The agent gives the terminal 10 seconds to answer <c>last_reply</c>; this leaves room for its answer.</summary>
    public static readonly TimeSpan LastReplyTimeout = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<Guid, RefreshState> _refresh = new();
    private readonly TelegramBackgroundWork _background = background ?? new TelegramBackgroundWork();

    /// <summary>Per user, the project last opened from the dashboard: the dashboard links to its topic.</summary>
    private readonly ConcurrentDictionary<Guid, TopicLink> _opened = new();

    /// <summary>The prompt each waiting tab last reported (<c>needs_you</c>), so a busy text can show its answer buttons.</summary>
    private readonly ConcurrentDictionary<(Guid UserId, string Machine, string TabId), BridgeNeedsYou> _prompts = new();

    /// <summary>When each tab's recent prompts were echoed, for <see cref="MaxEchoesPerTab"/>.</summary>
    private readonly ConcurrentDictionary<(Guid UserId, string Machine, string TabId), EchoTimes> _echoes = new();

    private TerminalOutbox? _outbox = outbox;

    /// <summary>The delivery outbox: the container's, or (when built by hand, in tests) one of its own that reports here.</summary>
    public TerminalOutbox Outbox => _outbox ??= new TerminalOutbox(relay, scopes, time, NullLogger<TerminalOutbox>.Instance) { Notices = this };

    /// <summary>True when the bot runs in topic mode (<see cref="TelegramTopics"/>): one topic for the assistant and one per project.</summary>
    public async Task<bool> TopicModeAsync(CancellationToken ct) => topics is not null && await topics.EnabledAsync(ct);

    public async Task<WorkspaceView> ViewAsync(Guid userId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var selection = await scope.ServiceProvider.GetRequiredService<IGetSelectionHandler>().ExecuteAsync(ct, new GetSelectionRequest(userId));
        return WorkspaceView.Resolve(selection, relay.GetMachines(userId));
    }

    /// <summary>
    /// Sends a fresh dashboard, pins it and makes it the one later updates edit. In topic mode it goes to the
    /// topic it was asked from (<paramref name="threadId"/>), else to the assistant's topic.
    /// </summary>
    public async Task SendDashboardAsync(Guid userId, long chatId, CancellationToken ct, int? threadId = null)
    {
        var (text, keyboard) = await RenderAsync(userId, ct);
        var messageId = !await TopicModeAsync(ct) ? await telegram.SendMessageAsync(chatId, text, keyboard, ct)
            : threadId is { } thread ? await telegram.SendMessageAsync(chatId, thread, text, keyboard, ct)
            : await topics!.SendToAssistantAsync(userId, chatId, text, keyboard, ct);
        await StoreDashboardAsync(userId, chatId, messageId, ct);
        await PinQuietlyAsync(chatId, messageId, ct);
    }

    /// <summary>
    /// Edits the user's dashboard to the current state, at most once per <see cref="MinEditInterval"/>:
    /// a request while an edit is already scheduled returns that edit, which renders the state of the
    /// moment it runs. Callers on hot paths do not await it; the task is for tests.
    /// </summary>
    public Task RefreshAsync(Guid userId)
    {
        var state = _refresh.GetOrAdd(userId, _ => new RefreshState());
        TaskCompletionSource done;
        TimeSpan wait;
        lock (state.Gate)
        {
            if (state.Scheduled is { } scheduled)
            {
                return scheduled.Task;
            }

            var now = time.GetUtcNow();
            var due = state.LastEdit is { } last && last + MinEditInterval > now ? last + MinEditInterval : now;
            wait = due - now;
            state.LastEdit = due;
            done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            state.Scheduled = done;
        }

        _ = RunRefreshAsync(userId, state, wait, done);
        return done.Task;
    }

    public async Task<string> SelectMachineAsync(Guid userId, MachinePresence machine, CancellationToken ct)
    {
        var selection = await SelectionAsync(userId, ct);
        // A tab id belongs to one machine; switching machines drops it.
        await SaveAsync(userId, selection.Mode, machine.Name, selection.Machine == machine.Name ? selection.TabId : null, ct);
        return machine.Online ? $"PC: {machine.Name}." : $"PC: {machine.Name} (offline right now).";
    }

    public async Task<string> SelectTabAsync(Guid userId, MachinePresence machine, BridgeTab tab, CancellationToken ct)
    {
        var selection = await SelectionAsync(userId, ct);
        if (!selection.WorkOn)
        {
            return TelegramBotTexts.WorkIsOff;
        }

        await SaveAsync(userId, selection.Mode, machine.Name, tab.TabId, ct);
        return $"Tab: {TelegramDashboard.TitleOf(tab)} on {machine.Name}.";
    }

    /// <summary>Selects a tab and switches to Work mode: the button under a finished turn or a waiting prompt.</summary>
    public async Task<string> GoToAsync(Guid userId, MachinePresence machine, BridgeTab tab, CancellationToken ct)
    {
        if (!(await SelectionAsync(userId, ct)).WorkOn)
        {
            return TelegramBotTexts.WorkIsOff;
        }

        await SaveAsync(userId, WorkspaceMode.Work, machine.Name, tab.TabId, ct);
        return $"🛠️ Work mode: {TelegramDashboard.TitleOf(tab)} on {machine.Name}.";
    }

    public async Task<string> SetModeAsync(Guid userId, WorkspaceMode mode, CancellationToken ct)
    {
        var selection = await SelectionAsync(userId, ct);
        if (mode == WorkspaceMode.Work)
        {
            if (!selection.WorkOn)
            {
                return TelegramBotTexts.WorkIsOff;
            }

            var view = WorkspaceView.Resolve(selection, relay.GetMachines(userId));
            if (!view.WorkAvailable)
            {
                return TelegramBotTexts.WorkUnavailable;
            }

            // Pin the machine Work mode resolved to, so the mode keeps driving it.
            var machine = view.Machine is { Online: true, BridgeAvailable: true } current ? current : view.Machines.First(m => m.Online && m.BridgeAvailable);
            await SaveAsync(userId, WorkspaceMode.Work, machine.Name, machine.Name == selection.Machine ? selection.TabId : null, ct);
            var tab = machine.Tabs.FirstOrDefault(t => t.TabId == selection.TabId && machine.Name == selection.Machine);
            return tab is null
                ? $"🛠️ Work mode on {machine.Name}. Pick a tab with /tabs or the buttons."
                : $"🛠️ Work mode: your messages are typed into {TelegramDashboard.TitleOf(tab)} on {machine.Name}.";
        }

        await SaveAsync(userId, WorkspaceMode.Assistant, selection.Machine, selection.TabId, ct);
        return TelegramBotTexts.AssistantMode;
    }

    /// <summary>
    /// Hands chat text for the selected tab to the delivery outbox, which types it in now or as soon as it can (an offline
    /// PC, a closed terminal or an open prompt only delay it; the user is told why). Returns what to tell the user right
    /// away, or null when it was accepted.
    /// </summary>
    public async Task<string?> SendTextAsync(Guid userId, string text, CancellationToken ct)
    {
        var selection = await SelectionAsync(userId, ct);
        var view = WorkspaceView.Resolve(selection, relay.GetMachines(userId));
        // The selected tab counts even while its PC is offline or its terminal closed: the text waits for it.
        var tabId = view.Tab?.TabId ?? (view.Machine?.Name == selection.Machine ? selection.TabId : null);
        var problem = view switch
        {
            { WorkEnabled: false } => TelegramBotTexts.WorkIsOff,
            { Machine: null } => TelegramBotTexts.WorkUnavailable,
            _ when tabId is null => TelegramBotTexts.PickTab,
            _ => null,
        };
        if (problem is not null)
        {
            return problem;
        }

        var project = view.Tab is { } tab ? WorkspaceProjects.KeyOf(view.Machine!.Name, tab) : null;
        return await EnqueueAsync(userId, view.Machine!.Name, tabId!, project, text, ct);
    }

    /// <summary>Checks and normalizes chat text, then stores it in the outbox. Null when accepted, else why not.</summary>
    private async Task<string?> EnqueueAsync(Guid userId, string machine, string tabId, string? project, string text, CancellationToken ct)
    {
        var normalized = BridgeRules.NormalizeText(text);
        if (BridgeRules.HasShellModeLine(normalized))
        {
            return TelegramBotTexts.ShellModeNotAllowed;
        }

        if (!BridgeRules.IsValidText(normalized))
        {
            return TelegramBotTexts.TextTooLongForTerminal;
        }

        return await Outbox.EnqueueAsync(userId, machine, tabId, project, normalized, ct) is null ? TelegramBotTexts.TooManyQueued : null;
    }

    /// <summary><c>/queue</c>: the user's texts still waiting for their terminals, with a cancel button each.</summary>
    public async Task<(string Text, TelegramKeyboard? Keyboard)> QueueAsync(Guid userId, CancellationToken ct)
    {
        var waiting = await Outbox.ListAsync(userId, TelegramDeliveryTexts.MaxListed + 1, ct);
        var machines = relay.GetMachines(userId);
        return TelegramDeliveryTexts.List(waiting, d => TabTitle(machines, d.Machine, d.TabId));
    }

    /// <summary>Answers at once: the outbox never waits for a send in progress, and tells the chat in the background.</summary>
    public async Task<string> CancelDeliveryAsync(Guid userId, Guid deliveryId, CancellationToken ct) => await Outbox.CancelAsync(userId, deliveryId, ct) switch
    {
        TerminalCancelOutcome.Cancelled => "Cancelled: it will not be sent.",
        TerminalCancelOutcome.CancelledMayBeTyped => "Cancelled: it will not be sent again, but it may already have been typed into the tab.",
        TerminalCancelOutcome.BeingSent => "It is being typed right now: too late to cancel.",
        _ => TelegramBotTexts.DeliveryNotWaiting,
    };

    public async Task<string> ResendDeliveryAsync(Guid userId, Guid deliveryId, CancellationToken ct) =>
        await Outbox.ResendAsync(userId, deliveryId, ct) ? "Sending it again." : TelegramBotTexts.DeliveryNotWaiting;

    public async Task<string?> ShowAsync(TerminalDelivery delivery, TerminalDeliveryNotice notice, CancellationToken ct)
    {
        if (await ChatAsync(delivery.UserId, ct) is not { } chatId)
        {
            return null;
        }

        var machines = relay.GetMachines(delivery.UserId);
        var prompt = KnownPrompt(delivery.UserId, machines, delivery.Machine, delivery.TabId);
        var text = TelegramDeliveryTexts.Text(delivery, notice, TabTitle(machines, delivery.Machine, delivery.TabId), prompt);
        var keyboard = TelegramDeliveryTexts.Keyboard(delivery, notice, prompt);
        if (NoticeMessage(delivery.NoticeRef) is (var noticeChat, var messageId) && noticeChat == chatId
            && await telegram.EditMessageAsync(chatId, messageId, text, keyboard, ct) != TelegramEditResult.Gone)
        {
            return delivery.NoticeRef;
        }

        var posted = await TopicModeAsync(ct)
            ? await SendToDeliveryTopicAsync(delivery, chatId, machines, text, keyboard, ct)
            : await telegram.SendMessageAsync(chatId, text, keyboard, ct);
        return string.Create(CultureInfo.InvariantCulture, $"{chatId}:{posted}");
    }

    async Task ITerminalDeliveryNotices.SendDroppedAsync(Guid userId, BridgeSendDropped dropped, CancellationToken ct)
    {
        if (await ChatAsync(userId, ct) is not { } chatId)
        {
            return;
        }

        var prompt = KnownPrompt(userId, relay.GetMachines(userId), dropped.Machine, dropped.TabId);
        var text = TelegramDashboard.SendDropped(dropped, prompt);
        var keyboard = prompt is null ? TelegramKeyboard.Empty : TelegramDashboard.NeedsYouKeyboard(prompt, selected: true);
        if (await TopicModeAsync(ct))
        {
            await SendToTabTopicAsync(userId, chatId, dropped.Machine, dropped.TabId, text, keyboard, ct);
            return;
        }

        await telegram.SendMessageAsync(chatId, text, keyboard, ct);
    }

    /// <summary>Topic mode: a delivery's message goes to its tab's project topic, which outlives the tab, else to the assistant's.</summary>
    private async Task<int> SendToDeliveryTopicAsync(
        TerminalDelivery delivery, long chatId, IReadOnlyList<MachinePresence> machines, string text, TelegramKeyboard keyboard, CancellationToken ct)
    {
        var tabOpen = machines.Any(m => m.Name == delivery.Machine && m.Tabs.Any(t => t.TabId == delivery.TabId));
        if (!tabOpen && delivery.ProjectKey is { } key && await topics!.FindAsync(delivery.UserId, chatId, key, ct) is { } topic)
        {
            return await topics.SendAsync(delivery.UserId, chatId, topic.Key, topic.Title, text, keyboard, ct);
        }

        return await SendToTabTopicAsync(delivery.UserId, chatId, delivery.Machine, delivery.TabId, text, keyboard, ct);
    }

    /// <summary>The prompt open in the tab: as its <c>needs_you</c> reported it, else the reason its tab list shows.</summary>
    private BridgeNeedsYou? KnownPrompt(Guid userId, IReadOnlyList<MachinePresence> machines, string machine, string tabId)
    {
        var tab = machines.FirstOrDefault(m => m.Name == machine)?.Tabs.FirstOrDefault(t => t.TabId == tabId);
        if (_prompts.TryGetValue((userId, machine, tabId), out var prompt) && tab is not { State: not BridgeTabState.Waiting })
        {
            return prompt;
        }

        return tab is { State: BridgeTabState.Waiting } ? new BridgeNeedsYou(machine, tabId, tab.Title, tab.Reason ?? string.Empty, []) : null;
    }

    private static string TabTitle(IReadOnlyList<MachinePresence> machines, string machine, string tabId) =>
        machines.FirstOrDefault(m => m.Name == machine)?.Tabs.FirstOrDefault(t => t.TabId == tabId) is { } tab ? TelegramDashboard.TitleOf(tab) : tabId;

    /// <summary>The chat and message of a notice reference (<c>chat:message</c>), or null.</summary>
    private static (long ChatId, int MessageId)? NoticeMessage(string? reference) =>
        reference?.Split(':') is [var chat, var message]
        && long.TryParse(chat, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var chatId)
        && int.TryParse(message, NumberStyles.None, CultureInfo.InvariantCulture, out var messageId)
            ? (chatId, messageId)
            : null;

    public async Task<string> ClearTabAsync(Guid userId, CancellationToken ct)
    {
        var view = await ViewAsync(userId, ct);
        if (Target(view) is { } problem)
        {
            return problem;
        }

        var outcome = await relay.SendBridgeCommandAsync(userId, view.Machine!.Name, BridgeCommand.Clear(view.Tab!.TabId), ct);
        return outcome == BridgeCommandOutcome.Sent
            ? $"🧹 Sent /clear to {TelegramDashboard.TitleOf(view.Tab)} on {view.Machine.Name}."
            : Unreachable(view.Machine.Name, outcome);
    }

    public async Task<string> AnswerAsync(Guid userId, MachinePresence machine, BridgeTab tab, string choice, CancellationToken ct)
    {
        var outcome = await relay.SendBridgeCommandAsync(userId, machine.Name, BridgeCommand.Answer(tab.TabId, choice), ct);
        return outcome == BridgeCommandOutcome.Sent ? $"Answered {TelegramDashboard.TitleOf(tab)}." : Unreachable(machine.Name, outcome);
    }

    /// <summary>Stores the user's Work switch and applies it to their agents. Refused while asleep (<c>/wake</c> first).</summary>
    public async Task<string> SetWorkEnabledAsync(Guid userId, bool enabled, CancellationToken ct)
    {
        SetWorkEnabledResponse stored;
        await using (var scope = scopes.CreateAsyncScope())
        {
            // The handler refuses on the same row it writes, so a /sleep can never be undone by a /workon.
            stored = await scope.ServiceProvider.GetRequiredService<ISetWorkEnabledHandler>().ExecuteAsync(ct, new SetWorkEnabledRequest(userId, enabled));
        }

        if (stored.Asleep)
        {
            return TelegramBotTexts.Asleep;
        }

        await relay.SetWorkEnabledAsync(userId, enabled, ct);
        _ = RefreshAsync(userId);
        return enabled ? TelegramBotTexts.WorkOn : TelegramBotTexts.WorkOff;
    }

    /// <summary>Puts the assistant to sleep: stored first, then every agent of the user is told and disconnected.</summary>
    public async Task<string> SleepAsync(Guid userId, CancellationToken ct)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISetAsleepHandler>().ExecuteAsync(ct, new SetAsleepRequest(userId, Asleep: true));
        }

        var cancelled = await relay.SleepAsync(userId, ct);
        _ = RefreshAsync(userId);
        return cancelled == 0 ? TelegramBotTexts.Sleeping : TelegramBotTexts.Sleeping + "\n" + TelegramBotTexts.PromptsCancelled(cancelled);
    }

    /// <summary>Wakes the assistant; the sleeping agents notice on their next poll and reconnect.</summary>
    public async Task<string> WakeAsync(Guid userId, CancellationToken ct)
    {
        SetAsleepResponse woken;
        await using (var scope = scopes.CreateAsyncScope())
        {
            woken = await scope.ServiceProvider.GetRequiredService<ISetAsleepHandler>().ExecuteAsync(ct, new SetAsleepRequest(userId, Asleep: false));
        }

        await relay.WakeAsync(userId, ct);
        _ = RefreshAsync(userId);
        return woken.Changed ? TelegramBotTexts.Waking : TelegramBotTexts.AlreadyAwake;
    }

    public async Task<bool> IsAsleepAsync(Guid userId, CancellationToken ct) => (await SelectionAsync(userId, ct)).Asleep;

    /// <summary>
    /// Starts <see cref="ShowLastTabReplyAsync"/> in the background: the terminal can take seconds to answer and
    /// updates are handled one at a time, so the update path never waits for it.
    /// </summary>
    public void ShowLastTabReplyLater(Guid userId, long chatId, string machine, BridgeTab tab) =>
        _background.Run(() => ShowLastTabReplyAsync(userId, chatId, machine, tab));

    /// <summary>
    /// Posts the tab's last Claude reply to the chat, so the user sees where that conversation stands. Asks the
    /// terminal (<c>last_reply</c>); when it cannot answer, has nothing, or times out, nothing is posted.
    /// </summary>
    public async Task ShowLastTabReplyAsync(Guid userId, long chatId, string machine, BridgeTab tab)
    {
        try
        {
            var result = await relay.RequestAsync(userId, machine, BridgeCommand.LastReply(tab.TabId), LastReplyTimeout, CancellationToken.None);
            if (result is { Ok: true, Text: { } text } && !string.IsNullOrWhiteSpace(text))
            {
                await telegram.SendMessageAsync(chatId, TelegramText.KeepEnd($"💬 Last reply in {TelegramDashboard.TitleOf(tab)}:\n", text), CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "Showing the last reply of a tab of user {UserId} failed.", userId);
        }
    }

    /// <summary>Posts the assistant's last reply (back in Assistant mode), when there is one since the last <c>/new</c>.</summary>
    public async Task ShowLastAssistantReplyAsync(Guid userId, long chatId, CancellationToken ct)
    {
        GetLastReplyResponse last;
        await using (var scope = scopes.CreateAsyncScope())
        {
            last = await scope.ServiceProvider.GetRequiredService<IGetLastReplyHandler>()
                .ExecuteAsync(ct, new GetLastReplyRequest(userId, ConversationChannels.Telegram));
        }

        if (last.Text is { } text && !string.IsNullOrWhiteSpace(text))
        {
            await telegram.SendMessageAsync(chatId, TelegramText.KeepEnd("💬 Last assistant reply:\n", text), ct);
        }
    }

    public Task MachinesChangedAsync(Guid userId, CancellationToken ct)
    {
        // A prompt is known only while its tab still waits.
        var machines = relay.GetMachines(userId);
        foreach (var key in _prompts.Keys.Where(k => k.UserId == userId).ToList())
        {
            if (machines.FirstOrDefault(m => m.Name == key.Machine)?.Tabs.FirstOrDefault(t => t.TabId == key.TabId) is not { State: BridgeTabState.Waiting })
            {
                _prompts.TryRemove(key, out _);
            }
        }

        // Never await Telegram on the agent's receive loop.
        _ = RefreshAsync(userId);
        return Outbox.MachinesChangedAsync(userId);
    }

    /// <summary>The text was typed but its Enter skipped: the outbox marks it as needing the user (in the background).</summary>
    public Task SendDroppedAsync(Guid userId, BridgeSendDropped dropped, CancellationToken ct)
    {
        _background.Run(async () =>
        {
            try
            {
                await Outbox.SendDroppedAsync(userId, dropped, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Handling send_dropped for user {UserId} failed.", userId);
            }
        });
        return Task.CompletedTask;
    }

    /// <summary>
    /// Shows a finished turn. When the user typed the message that started it at the computer (<see cref="EchoOf"/>),
    /// that message is shown first, quoted, then the reply as always.
    /// </summary>
    public async Task TurnFinishedAsync(Guid userId, BridgeTurnFinished turn, CancellationToken ct)
    {
        await Outbox.TurnFinishedAsync(userId, turn.Machine, turn.TabId);
        if (await ChatAsync(userId, ct) is not { } chatId)
        {
            return;
        }

        var topicMode = await TopicModeAsync(ct);
        if (turn.Prompt is not null)
        {
            // Deciding and sending the echo both stay in here: nothing on its side may cost the user the reply.
            try
            {
                if (await EchoOf(userId, turn, ct) is { } echo)
                {
                    _ = topicMode
                        ? await SendToTabTopicAsync(userId, chatId, turn.Machine, turn.TabId, echo, ct)
                        : await telegram.SendQuotedMessageAsync(chatId, null, echo, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The user's text is never logged.
                logger.LogWarning(ex, "Showing the prompt of a finished turn of user {UserId} failed.", userId);
            }
        }

        if (topicMode)
        {
            // In its project's topic the message needs no "go to" button: the topic is the way there.
            await SendToTabTopicAsync(userId, chatId, turn.Machine, turn.TabId, TelegramDashboard.TurnFinished(turn), null, ct);
            return;
        }

        var view = await ViewAsync(userId, ct);
        var chunks = TelegramText.Split(TelegramDashboard.TurnFinished(turn));
        for (var i = 0; i < chunks.Count; i++)
        {
            if (i == chunks.Count - 1 && !IsSelected(view, turn.Machine, turn.TabId))
            {
                await telegram.SendMessageAsync(chatId, chunks[i], TelegramDashboard.GoToKeyboard(turn.Machine, turn.TabId), ct);
            }
            else
            {
                await telegram.SendMessageAsync(chatId, chunks[i], ct);
            }
        }
    }

    /// <summary>
    /// The quoted message showing what the user typed at the computer to start this turn, or null: only for a prompt the
    /// terminal says was typed there (not one from chat, <see cref="BridgeTurnPrompt.Bridge"/>, nor one whose delivery id
    /// names a text from chat), in a tab the user's tab list shows with remote control on, while the user has echo on
    /// (<c>/echo</c>), and at most <see cref="MaxEchoesPerTab"/> per tab within <see cref="EchoWindow"/>.
    /// </summary>
    private async Task<TelegramQuotedText?> EchoOf(Guid userId, BridgeTurnFinished turn, CancellationToken ct)
    {
        if (turn.Prompt is not { Source: BridgeTurnPrompt.Terminal } prompt)
        {
            return null;
        }

        var tab = relay.GetMachines(userId).FirstOrDefault(m => m.Name == turn.Machine)?.Tabs.FirstOrDefault(t => t.TabId == turn.TabId);
        if (tab is not { Remote: true })
        {
            return null;
        }

        if (prompt.DeliveryId is { } deliveryId && await Outbox.IsChatDeliveryAsync(userId, deliveryId, ct))
        {
            return null;
        }

        if (!(await SelectionAsync(userId, ct)).EchoPrompts || !TakeEchoSlot(userId, turn.Machine, turn.TabId))
        {
            return null;
        }

        return TelegramDashboard.PromptEcho(turn, prompt);
    }

    /// <summary>
    /// Counts an echo against its tab's cap: false (skip it) when the tab already had <see cref="MaxEchoesPerTab"/> within the
    /// last <see cref="EchoWindow"/>. In memory; a runaway script typing into a tab cannot flood the chat.
    /// </summary>
    private bool TakeEchoSlot(Guid userId, string machine, string tabId)
    {
        var now = time.GetUtcNow();
        PruneEchoes(now);
        while (true)
        {
            var recent = _echoes.GetOrAdd((userId, machine, tabId), _ => new EchoTimes());
            lock (recent)
            {
                if (recent.Retired)
                {
                    // Pruned between the lookup and the lock: count in the tab's new entry instead.
                    continue;
                }

                while (recent.Times.TryPeek(out var oldest) && now - oldest >= EchoWindow)
                {
                    recent.Times.Dequeue();
                }

                if (recent.Times.Count >= MaxEchoesPerTab)
                {
                    return false;
                }

                recent.Times.Enqueue(now);
                return true;
            }
        }
    }

    /// <summary>Forgets the tabs with no echo within <see cref="EchoWindow"/>, so closed tabs never pile up in memory.</summary>
    private void PruneEchoes(DateTimeOffset now)
    {
        foreach (var entry in _echoes)
        {
            lock (entry.Value)
            {
                // An entry still empty was just added and is about to count its first echo: never pruned.
                if (entry.Value.Times.Count == 0 || now - entry.Value.Times.Last() < EchoWindow)
                {
                    continue;
                }

                entry.Value.Retired = true;
                ((ICollection<KeyValuePair<(Guid, string, string), EchoTimes>>)_echoes).Remove(entry);
            }
        }
    }

    /// <summary>How many tabs have echoes counted right now; exposed for tests.</summary>
    public int TrackedEchoTabs => _echoes.Count;

    private sealed class EchoTimes
    {
        public Queue<DateTimeOffset> Times { get; } = new();

        /// <summary>Removed from the map by <see cref="PruneEchoes"/>: a caller holding it looks it up again.</summary>
        public bool Retired { get; set; }
    }

    /// <summary><c>/echo on</c>, <c>/echo off</c>: stores whether prompts typed at the computer are shown here.</summary>
    public async Task<string> SetEchoPromptsAsync(Guid userId, bool enabled, CancellationToken ct)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISetEchoPromptsHandler>().ExecuteAsync(ct, new SetEchoPromptsRequest(userId, enabled));
        }

        return enabled ? TelegramBotTexts.EchoOn : TelegramBotTexts.EchoOff;
    }

    /// <summary><c>/echo</c> without an argument: the current setting and how to change it.</summary>
    public async Task<string> EchoStatusAsync(Guid userId, CancellationToken ct) =>
        (await SelectionAsync(userId, ct)).EchoPrompts ? TelegramBotTexts.EchoOn : TelegramBotTexts.EchoOff;

    public async Task NeedsYouAsync(Guid userId, BridgeNeedsYou request, CancellationToken ct)
    {
        _prompts[(userId, request.Machine, request.TabId)] = request;
        if (await ChatAsync(userId, ct) is not { } chatId)
        {
            return;
        }

        if (await TopicModeAsync(ct))
        {
            await SendToTabTopicAsync(userId, chatId, request.Machine, request.TabId, TelegramDashboard.NeedsYou(request),
                TelegramDashboard.NeedsYouKeyboard(request, selected: true), ct);
            return;
        }

        var view = await ViewAsync(userId, ct);
        await telegram.SendMessageAsync(chatId, TelegramDashboard.NeedsYou(request),
            TelegramDashboard.NeedsYouKeyboard(request, IsSelected(view, request.Machine, request.TabId)), ct);
    }

    public async Task CommandFailedAsync(Guid userId, BridgeCommandFailed failure, CancellationToken ct)
    {
        if (await ChatAsync(userId, ct) is not { } chatId)
        {
            return;
        }

        if (await TopicModeAsync(ct))
        {
            await SendToTabTopicAsync(userId, chatId, failure.Machine, failure.TabId, TelegramDashboard.CommandFailed(failure), null, ct);
            return;
        }

        await telegram.SendMessageAsync(chatId, TelegramDashboard.CommandFailed(failure), ct);
    }

    /// <summary>
    /// Topic mode, a project button of the dashboard: the project's topic is created when needed, the PC becomes
    /// the one its text goes to, the dashboard links to the topic and the topic shows where the tab stands.
    /// </summary>
    public async Task<string> OpenProjectAsync(Guid userId, long chatId, MachinePresence machine, WorkspaceProject project, CancellationToken ct)
    {
        if (!(await SelectionAsync(userId, ct)).WorkOn)
        {
            return TelegramBotTexts.WorkIsOff;
        }

        if (await topics!.EnsureAsync(userId, chatId, project.Key, project.Title, ct) is not { } topic)
        {
            return TelegramBotTexts.TopicUnavailable;
        }

        if (WorkspaceProjects.Resolve([machine], project.Key, machine.Name, topic.TabId) is not ProjectTarget.Found found)
        {
            return $"{project.Title} has no open tab on {machine.Name}.";
        }

        await topics.SetTargetAsync(userId, chatId, topic, machine.Name, found.Tab.TabId, ct);
        if (await topics.LinkAsync(topic.ThreadId, ct) is { } url)
        {
            _opened[userId] = new TopicLink(project.Title, url);
            _ = RefreshAsync(userId);
        }

        await AnnounceTargetAsync(userId, chatId, topic, found, ct);
        return $"📁 {project.Title} on {machine.Name}.";
    }

    /// <summary>After <c>/topics_reset</c>: the dashboard stops linking to a project topic that no longer exists.</summary>
    public void ForgetOpenedTopic(Guid userId)
    {
        if (_opened.TryRemove(userId, out _))
        {
            _ = RefreshAsync(userId);
        }
    }

    /// <summary>Topic mode: sends a project's text to another PC from now on (the switch buttons, <c>/pc &lt;name&gt;</c> in the topic).</summary>
    public async Task<string> SwitchProjectMachineAsync(Guid userId, long chatId, TelegramTopicItem topic, MachinePresence machine, CancellationToken ct)
    {
        if (!(await SelectionAsync(userId, ct)).WorkOn)
        {
            return TelegramBotTexts.WorkIsOff;
        }

        if (WorkspaceProjects.Resolve([machine], topic.Key, machine.Name, topic.TabId) is not ProjectTarget.Found found)
        {
            return $"{topic.Title} has no open tab on {machine.Name}.";
        }

        await topics!.SetTargetAsync(userId, chatId, topic, machine.Name, found.Tab.TabId, ct);
        await AnnounceTargetAsync(userId, chatId, topic, found, ct);
        return $"💻 {topic.Title} → {machine.Name}.";
    }

    /// <summary>The user's project topic whose key has this button key, or null.</summary>
    public async Task<TelegramTopicItem?> FindTopicAsync(Guid userId, long chatId, string key, CancellationToken ct) =>
        (await topics!.ListAsync(userId, chatId, ct)).FirstOrDefault(t => t.Key != WorkspaceProjects.AssistantKey && TelegramCallbacks.Key(t.Key) == key);

    /// <summary>The project of this button key open on the machine, or null.</summary>
    public static WorkspaceProject? FindProject(MachinePresence machine, string key) =>
        WorkspaceProjects.On(machine).FirstOrDefault(p => TelegramCallbacks.Key(p.Key) == key);

    /// <summary>
    /// Topic mode: types text from a project's topic into its tab on the chosen PC. Returns what to tell the user
    /// (with buttons when the PC has to be chosen), or null text when it went out.
    /// </summary>
    public async Task<(string? Text, TelegramKeyboard? Keyboard)> SendToProjectAsync(Guid userId, long chatId, TelegramTopicItem topic, string text, CancellationToken ct)
    {
        var normalized = BridgeRules.NormalizeText(text);
        if (BridgeRules.HasShellModeLine(normalized))
        {
            return (TelegramBotTexts.ShellModeNotAllowed, null);
        }

        var (target, problem) = await ProjectTargetAsync(userId, chatId, topic, ct);
        if (target is not null)
        {
            return (await EnqueueAsync(userId, target.Machine.Name, target.Tab.TabId, topic.Key, text, ct), null);
        }

        // Open on no online PC right now: the text still waits for the PC and tab last used for the project.
        if (problem.Text == TelegramBotTexts.ProjectNotOpen(topic.Title) && topic is { Machine: { } machine, TabId: { } tabId })
        {
            return (await EnqueueAsync(userId, machine, tabId, topic.Key, text, ct), null);
        }

        return problem;
    }

    /// <summary>Topic mode: <c>/clear</c> in a project's topic clears its tab's Claude conversation.</summary>
    public async Task<(string Text, TelegramKeyboard? Keyboard)> ClearProjectAsync(Guid userId, long chatId, TelegramTopicItem topic, CancellationToken ct)
    {
        var (target, problem) = await ProjectTargetAsync(userId, chatId, topic, ct);
        if (target is null)
        {
            return (problem.Text!, problem.Keyboard);
        }

        var outcome = await relay.SendBridgeCommandAsync(userId, target.Machine.Name, BridgeCommand.Clear(target.Tab.TabId), ct);
        return (outcome == BridgeCommandOutcome.Sent
            ? $"🧹 Sent /clear to {TelegramDashboard.TitleOf(target.Tab)} on {target.Machine.Name}."
            : Unreachable(target.Machine.Name, outcome), null);
    }

    /// <summary>Topic mode: <c>/pc</c> in a project's topic shows which PC its text goes to and the others it is open on.</summary>
    public (string Text, TelegramKeyboard? Keyboard) ProjectMachines(Guid userId, TelegramTopicItem topic)
    {
        var machines = WorkspaceProjects.MachinesWith(relay.GetMachines(userId), topic.Key);
        if (machines.Count == 0)
        {
            return (TelegramBotTexts.ProjectNotOpen(topic.Title), null);
        }

        var chosen = machines.Any(m => m.Name == topic.Machine) ? topic.Machine : null;
        var text = chosen is null ? $"{topic.Title}: pick the PC your messages go to." : $"{topic.Title}: your messages go to {chosen}.";
        return (text, TelegramDashboard.MachineSwitchKeyboard(topic.Key, machines, chosen));
    }

    /// <summary>
    /// The tab a project's text goes to (remembering it when it changed), or what to tell the user: the project is
    /// open nowhere, or on several PCs and none was chosen yet (with the buttons to choose).
    /// </summary>
    private async Task<(ProjectTarget.Found? Target, (string? Text, TelegramKeyboard? Keyboard) Problem)> ProjectTargetAsync(
        Guid userId, long chatId, TelegramTopicItem topic, CancellationToken ct)
    {
        if (!(await SelectionAsync(userId, ct)).WorkOn)
        {
            return (null, (TelegramBotTexts.WorkIsOff, null));
        }

        var machines = relay.GetMachines(userId);
        switch (WorkspaceProjects.Resolve(machines, topic.Key, topic.Machine, topic.TabId))
        {
            case ProjectTarget.Found found:
                await topics!.SetTargetAsync(userId, chatId, topic, found.Machine.Name, found.Tab.TabId, ct);
                return (found, (null, null));
            case ProjectTarget.Ambiguous ambiguous:
                return (null, (TelegramBotTexts.PickProjectMachine(topic.Title), TelegramDashboard.MachineSwitchKeyboard(topic.Key, ambiguous.Machines, null)));
            default:
                return (null, (TelegramBotTexts.ProjectNotOpen(topic.Title), null));
        }
    }

    /// <summary>
    /// Posts in the project's topic which PC and tab its text now goes to (with the switch buttons when the project
    /// is open on several PCs), then the tab's last reply, so the topic shows where that conversation stands.
    /// </summary>
    private async Task AnnounceTargetAsync(Guid userId, long chatId, TelegramTopicItem topic, ProjectTarget.Found target, CancellationToken ct)
    {
        var machines = WorkspaceProjects.MachinesWith(relay.GetMachines(userId), topic.Key);
        var keyboard = machines.Count > 1 ? TelegramDashboard.MachineSwitchKeyboard(topic.Key, machines, target.Machine.Name) : null;
        await topics!.SendAsync(userId, chatId, topic.Key, topic.Title,
            $"📌 {topic.Title} · {target.Machine.Name} · {TelegramDashboard.TitleOf(target.Tab)}", keyboard, ct);
        var tab = target.Tab;
        var machine = target.Machine.Name;
        _background.Run(() => ShowLastReplyInTopicAsync(userId, chatId, machine, tab, topic));
    }

    private async Task ShowLastReplyInTopicAsync(Guid userId, long chatId, string machine, BridgeTab tab, TelegramTopicItem topic)
    {
        try
        {
            var result = await relay.RequestAsync(userId, machine, BridgeCommand.LastReply(tab.TabId), LastReplyTimeout, CancellationToken.None);
            if (result is { Ok: true, Text: { } text } && !string.IsNullOrWhiteSpace(text))
            {
                await topics!.SendAsync(userId, chatId, topic.Key, topic.Title,
                    TelegramText.KeepEnd($"💬 Last reply in {TelegramDashboard.TitleOf(tab)}:\n", text), null, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "Showing the last reply of a tab of user {UserId} failed.", userId);
        }
    }

    /// <summary>
    /// Topic mode: a terminal event goes to the topic of its tab's project, created when needed; when the tab is
    /// already gone (or the event names none) it goes to the assistant's topic.
    /// </summary>
    private async Task<int> SendToTabTopicAsync(Guid userId, long chatId, string machine, string tabId, string text, TelegramKeyboard? keyboard, CancellationToken ct)
    {
        var tab = relay.GetMachines(userId).FirstOrDefault(m => m.Name == machine)?.Tabs.FirstOrDefault(t => t.TabId == tabId);
        if (tab is null)
        {
            return await topics!.SendToAssistantAsync(userId, chatId, text, keyboard, ct);
        }

        return await topics!.SendAsync(userId, chatId, WorkspaceProjects.KeyOf(machine, tab), WorkspaceProjects.TitleOf(tab), text, keyboard, ct);
    }

    /// <summary>As the text overload, for a message with a quoted part; routed the same way, so it lands next to the event it goes with.</summary>
    private async Task<int> SendToTabTopicAsync(Guid userId, long chatId, string machine, string tabId, TelegramQuotedText message, CancellationToken ct)
    {
        var tab = relay.GetMachines(userId).FirstOrDefault(m => m.Name == machine)?.Tabs.FirstOrDefault(t => t.TabId == tabId);
        return tab is null
            ? await topics!.SendQuotedAsync(userId, chatId, WorkspaceProjects.AssistantKey, TelegramTopics.AssistantTitle, message, ct)
            : await topics!.SendQuotedAsync(userId, chatId, WorkspaceProjects.KeyOf(machine, tab), WorkspaceProjects.TitleOf(tab), message, ct);
    }

    private async Task<(string Text, TelegramKeyboard Keyboard)> RenderAsync(Guid userId, CancellationToken ct)
    {
        var view = await ViewAsync(userId, ct);
        return await TopicModeAsync(ct)
            ? TelegramDashboard.RenderTopics(view, _opened.GetValueOrDefault(userId))
            : TelegramDashboard.Render(view);
    }

    /// <summary>The user's machine whose name has this button key, or null.</summary>
    public MachinePresence? FindMachine(Guid userId, string key) =>
        relay.GetMachines(userId).FirstOrDefault(m => TelegramCallbacks.Key(m.Name) == key);

    public static BridgeTab? FindTab(MachinePresence machine, string key) =>
        machine.Tabs.FirstOrDefault(t => TelegramCallbacks.Key(t.TabId) == key);

    private static bool IsSelected(WorkspaceView view, string machine, string tabId) =>
        view.Mode == WorkspaceMode.Work && view.Machine?.Name == machine && view.Tab?.TabId == tabId;

    /// <summary>Why Work mode cannot type into a tab right now, or null when it can.</summary>
    private static string? Target(WorkspaceView view) => view switch
    {
        { WorkEnabled: false } => TelegramBotTexts.WorkIsOff,
        { Machine: null } => TelegramBotTexts.WorkUnavailable,
        { Machine.Online: false } => $"{view.Machine.Name} is offline. /home switches back to the assistant.",
        { Machine.BridgeAvailable: false } => $"No terminal is running on {view.Machine.Name}.",
        { Tab: null } => TelegramBotTexts.PickTab,
        _ => null,
    };

    private static string Unreachable(string machine, BridgeCommandOutcome outcome) => outcome switch
    {
        BridgeCommandOutcome.MachineOffline => $"{machine} is offline.",
        BridgeCommandOutcome.NoBridge => $"No terminal is running on {machine}.",
        BridgeCommandOutcome.WorkDisabled => TelegramBotTexts.WorkIsOff,
        _ => "That request is not valid for a terminal.",
    };

    private async Task RunRefreshAsync(Guid userId, RefreshState state, TimeSpan wait, TaskCompletionSource done)
    {
        try
        {
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, time);
            }

            lock (state.Gate)
            {
                // From here on a new change needs a new edit: this one may already have read the state.
                state.Scheduled = null;
            }

            await EditDashboardAsync(userId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Refreshing the dashboard of user {UserId} failed.", userId);
        }
        finally
        {
            lock (state.Gate)
            {
                if (ReferenceEquals(state.Scheduled, done))
                {
                    state.Scheduled = null;
                }
            }

            done.TrySetResult();
        }
    }

    /// <summary>Only an existing dashboard is edited: the bot never posts one the user did not ask for.</summary>
    private async Task EditDashboardAsync(Guid userId, CancellationToken ct)
    {
        GetTelegramChatResponse chat;
        await using (var scope = scopes.CreateAsyncScope())
        {
            chat = await scope.ServiceProvider.GetRequiredService<IGetTelegramChatHandler>().ExecuteAsync(ct, new GetTelegramChatRequest(userId));
        }

        if (chat is not { ChatId: { } chatId, DashboardMessageId: { } messageId })
        {
            return;
        }

        var (text, keyboard) = await RenderAsync(userId, ct);
        if (await telegram.EditMessageAsync(chatId, messageId, text, keyboard, ct) == TelegramEditResult.Gone)
        {
            var replacement = await TopicModeAsync(ct)
                ? await topics!.SendToAssistantAsync(userId, chatId, text, keyboard, ct)
                : await telegram.SendMessageAsync(chatId, text, keyboard, ct);
            await StoreDashboardAsync(userId, chatId, replacement, ct);
            await PinQuietlyAsync(chatId, replacement, ct);
        }
    }

    private async Task<GetSelectionResponse> SelectionAsync(Guid userId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IGetSelectionHandler>().ExecuteAsync(ct, new GetSelectionRequest(userId));
    }

    private async Task SaveAsync(Guid userId, WorkspaceMode mode, string? machine, string? tabId, CancellationToken ct)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISaveSelectionHandler>().ExecuteAsync(ct, new SaveSelectionRequest(userId, mode, machine, tabId));
        }

        _ = RefreshAsync(userId);
    }

    private async Task<long?> ChatAsync(Guid userId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IGetTelegramChatHandler>().ExecuteAsync(ct, new GetTelegramChatRequest(userId))).ChatId;
    }

    private async Task StoreDashboardAsync(Guid userId, long chatId, int messageId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISetDashboardMessageHandler>()
            .ExecuteAsync(ct, new SetDashboardMessageRequest(userId, chatId, messageId));
    }

    /// <summary>Pinning is a convenience; a chat where it fails still has a working dashboard.</summary>
    private async Task PinQuietlyAsync(long chatId, int messageId, CancellationToken ct)
    {
        try
        {
            await telegram.PinMessageAsync(chatId, messageId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "Pinning the dashboard in chat {ChatId} failed.", chatId);
        }
    }

    private sealed class RefreshState
    {
        public Lock Gate { get; } = new();

        /// <summary>When the last edit ran or the scheduled one will run.</summary>
        public DateTimeOffset? LastEdit { get; set; }

        /// <summary>The edit waiting to run; requests meanwhile join it.</summary>
        public TaskCompletionSource? Scheduled { get; set; }
    }
}
