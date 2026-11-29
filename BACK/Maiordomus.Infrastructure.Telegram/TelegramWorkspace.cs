using System.Collections.Concurrent;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Telegram.GetTelegramChat;
using Maiordomus.Application.Features.Telegram.SetDashboardMessage;
using Maiordomus.Application.Features.Workspace;
using Maiordomus.Application.Features.Workspace.GetSelection;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// The Telegram side of modes, machines and terminal tabs: keeps each user's pinned dashboard up to
/// date, applies what the user picks (from commands or buttons) and shows what the terminals report.
/// A singleton, because the dashboard edits are rate-limited per user across all updates; it opens a
/// scope for every database access. Every machine and tab is looked up in the user's own list from
/// <see cref="IAgentRelay.GetMachines"/>, so nothing from chat can reach another user's machine.
/// </summary>
public sealed class TelegramWorkspace(
    ITelegramApi telegram,
    IAgentRelay relay,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<TelegramWorkspace> logger) : IWorkspaceEvents
{
    /// <summary>Telegram allows about one edit per second per chat; faster changes are folded into the next edit.</summary>
    public static readonly TimeSpan MinEditInterval = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<Guid, RefreshState> _refresh = new();

    public async Task<WorkspaceView> ViewAsync(Guid userId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var selection = await scope.ServiceProvider.GetRequiredService<IGetSelectionHandler>().ExecuteAsync(ct, new GetSelectionRequest(userId));
        return WorkspaceView.Resolve(selection, relay.GetMachines(userId));
    }

    /// <summary>Sends a fresh dashboard, pins it and makes it the one later updates edit.</summary>
    public async Task SendDashboardAsync(Guid userId, long chatId, CancellationToken ct)
    {
        var (text, keyboard) = TelegramDashboard.Render(await ViewAsync(userId, ct));
        var messageId = await telegram.SendMessageAsync(chatId, text, keyboard, ct);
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
        await SaveAsync(userId, selection.Mode, machine.Name, tab.TabId, ct);
        return $"Tab: {TelegramDashboard.TitleOf(tab)} on {machine.Name}.";
    }

    /// <summary>Selects a tab and switches to Work mode: the button under a finished turn or a waiting prompt.</summary>
    public async Task<string> GoToAsync(Guid userId, MachinePresence machine, BridgeTab tab, CancellationToken ct)
    {
        await SaveAsync(userId, WorkspaceMode.Work, machine.Name, tab.TabId, ct);
        return $"🛠️ Work mode: {TelegramDashboard.TitleOf(tab)} on {machine.Name}.";
    }

    public async Task<string> SetModeAsync(Guid userId, WorkspaceMode mode, CancellationToken ct)
    {
        var selection = await SelectionAsync(userId, ct);
        if (mode == WorkspaceMode.Work)
        {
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

    /// <summary>Types chat text into the selected tab. Returns what to tell the user, or null when it went out.</summary>
    public async Task<string?> SendTextAsync(Guid userId, string text, CancellationToken ct)
    {
        var view = await ViewAsync(userId, ct);
        if (Target(view) is { } problem)
        {
            return problem;
        }

        var normalized = BridgeRules.NormalizeText(text);
        if (BridgeRules.HasShellModeLine(normalized))
        {
            return TelegramBotTexts.ShellModeNotAllowed;
        }

        var outcome = await relay.SendBridgeCommandAsync(userId, view.Machine!.Name, BridgeCommand.SendText(view.Tab!.TabId, normalized), ct);
        return outcome switch
        {
            BridgeCommandOutcome.Sent => null,
            BridgeCommandOutcome.Invalid => TelegramBotTexts.TextTooLongForTerminal,
            _ => Unreachable(view.Machine.Name, outcome),
        };
    }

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

    public Task MachinesChangedAsync(Guid userId, CancellationToken ct)
    {
        // Never await Telegram on the agent's receive loop.
        _ = RefreshAsync(userId);
        return Task.CompletedTask;
    }

    public async Task TurnFinishedAsync(Guid userId, BridgeTurnFinished turn, CancellationToken ct)
    {
        if (await ChatAsync(userId, ct) is not { } chatId)
        {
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

    public async Task NeedsYouAsync(Guid userId, BridgeNeedsYou request, CancellationToken ct)
    {
        if (await ChatAsync(userId, ct) is not { } chatId)
        {
            return;
        }

        var view = await ViewAsync(userId, ct);
        await telegram.SendMessageAsync(chatId, TelegramDashboard.NeedsYou(request),
            TelegramDashboard.NeedsYouKeyboard(request, IsSelected(view, request.Machine, request.TabId)), ct);
    }

    public async Task CommandFailedAsync(Guid userId, BridgeCommandFailed failure, CancellationToken ct)
    {
        if (await ChatAsync(userId, ct) is { } chatId)
        {
            await telegram.SendMessageAsync(chatId, TelegramDashboard.CommandFailed(failure), ct);
        }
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

        var (text, keyboard) = TelegramDashboard.Render(await ViewAsync(userId, ct));
        if (await telegram.EditMessageAsync(chatId, messageId, text, keyboard, ct) == TelegramEditResult.Gone)
        {
            var replacement = await telegram.SendMessageAsync(chatId, text, keyboard, ct);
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
