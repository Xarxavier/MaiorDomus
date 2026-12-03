using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Workspace.GetSelection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Application.Features.Terminal;

/// <summary>
/// The terminal tools of the user's Claude (list tabs, clone a repository, open a tab with Claude, type
/// into a tab) on any of the user's machines. Chat content reaching Claude is untrusted, so the acting
/// tools never act directly: each one stores a pending action for that user, asks the user to confirm
/// it on their chat (<see cref="ITerminalConfirmations"/>) and only runs it when the user presses the
/// confirm button (<see cref="DecideAsync"/>). A pending action expires after <see cref="ConfirmationWindow"/>.
/// </summary>
/// <remarks>
/// A singleton, like the agent hub: pending actions live in memory and do not survive a server restart
/// (the user then simply asks again). Every machine and tab is resolved against the user's own list from
/// <see cref="IAgentRelay.GetMachines"/>, and a confirmation key resolves only among the pressing user's own
/// pending actions, so nobody can confirm, or target, another user's action or machine.
/// </remarks>
public sealed class TerminalActions(
    IAgentRelay relay,
    ITerminalConfirmations confirmations,
    IUserNotifier notifier,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<TerminalActions> logger,
    TerminalOutbox outbox)
{
    public static readonly TimeSpan ConfirmationWindow = TimeSpan.FromMinutes(10);

    /// <summary>How long a tool waits for the agent to say where it would clone (no side effects).</summary>
    public static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The agent stops git after 10 minutes; this leaves room for its answer.</summary>
    public static readonly TimeSpan CloneTimeout = TimeSpan.FromMinutes(11);

    /// <summary>The agent gives the terminal 10 seconds to answer.</summary>
    public static readonly TimeSpan TerminalTimeout = TimeSpan.FromSeconds(30);

    public const int MaxPendingPerUser = 10;

    /// <summary>
    /// The longest confirmation message (Telegram's limit). Every part of it is bounded so that it always
    /// fits whole: the user never confirms text that was cut off.
    /// </summary>
    public const int MaxMessageLength = 4096;

    /// <summary>
    /// The longest prompt or text these tools accept: the confirmation shows it whole, so it must fit in the
    /// message next to everything else. A shorter one with very many lines can still not fit (each shown line
    /// costs a prefix) and is refused with <c>msnTerminalRequestTooLong</c> too.
    /// </summary>
    public const int MaxPromptLength = 3000;

    /// <summary>The longest URL or folder shown as is; a longer one is shown by its start and end, with its length.</summary>
    public const int MaxShownLength = 300;

    public const string Footer = "Nothing happens unless you confirm. This request expires in 10 minutes.";

    private const string PreviewPrefix = "│ ";

    /// <summary>Room kept for the note that says how much of a preview is not shown.</summary>
    private const int NoteReserve = 100;

    private readonly ConcurrentDictionary<string, PendingTerminalAction> _pending = new(StringComparer.Ordinal);

    /// <summary>Pending actions of every user; for tests and diagnostics.</summary>
    public int PendingCount => _pending.Count;

    public async Task<TerminalTabsResponse> ListAsync(Guid userId, string? machine, CancellationToken ct)
    {
        var selected = (await WorkSelectionAsync(userId, ct)).Machine;
        var machines = relay.GetMachines(userId);
        if (machine is not null)
        {
            machines = [FindMachine(machines, machine)];
        }

        return new TerminalTabsResponse([.. machines.Select(m => new TerminalMachineItem(
            m.Name,
            m.Online,
            m.Name == selected,
            m.Online && m.BridgeAvailable,
            [.. m.Tabs.Select(t => new TerminalTabItem(t.TabId, t.Title, StateName(t.State), t.Focused, t.Remote, t.Cwd, t.Reason))]))]);
    }

    /// <summary>
    /// Asks to clone <paramref name="url"/> on a machine. The agent first says where it would put it: a taken
    /// folder is answered at once (<see cref="TerminalActionResponse.AlreadyExists"/>, nothing pending); otherwise
    /// the user confirms the clone into that exact folder, and with <paramref name="open"/> a Claude tab opens
    /// there afterwards with <paramref name="prompt"/>.
    /// </summary>
    public async Task<TerminalActionResponse> RequestCloneAsync(
        Guid userId, string url, string? machine, bool open, string? prompt, string? title, CancellationToken ct)
    {
        await WorkSelectionAsync(userId, ct);
        url = url.Trim();
        if (!BridgeRules.IsValidCloneUrl(url))
        {
            throw new BusinessException(ErrorCodes.RepoUrlInvalid);
        }

        var checkedPrompt = open ? CheckPrompt(prompt) : null;
        var checkedTitle = open ? CheckTitle(title) : null;
        var target = await ResolveMachineAsync(userId, machine, needsTerminal: open, ct);
        var resolved = await relay.RequestAsync(userId, target.Name, BridgeCommand.ResolveClone(url), ResolveTimeout, ct);
        if (resolved.Outcome == BridgeCommandOutcome.MachineOffline)
        {
            throw new BusinessException(ErrorCodes.TerminalMachineOffline);
        }

        if (!resolved.Ok || resolved.Path is not { } path || !BridgeRules.IsValidPath(path))
        {
            throw new BusinessException(resolved.Error == "invalid" ? ErrorCodes.RepoUrlInvalid : ErrorCodes.TerminalAgentUnavailable);
        }

        if (resolved.Exists)
        {
            return new TerminalActionResponse(TerminalActionResponse.AlreadyExists, target.Name, Path: path, Code: ErrorCodes.RepoAlreadyExists);
        }

        var lines = new List<string> { "🤖 Your Claude asks to clone a repository.", $"PC: {target.Name}", $"Repository: {Shorten(url)}", $"Into: {Shorten(path)}" };
        if (open)
        {
            lines.Add("Then open a terminal tab there with Claude" + (checkedTitle is null ? string.Empty : $" (tab \"{checkedTitle}\")") + (checkedPrompt is null ? "." : ", starting with:"));
        }

        return await AskAsync(userId, lines, checkedPrompt, key => new PendingTerminalAction(
            key, userId, TerminalActionKind.Clone, target.Name, Expiry(), Url: url, Path: path, Title: checkedTitle, Prompt: checkedPrompt, Open: open), ct);
    }

    /// <summary>Asks to open a terminal tab in <paramref name="path"/> with Claude started, typing <paramref name="prompt"/> first.</summary>
    public async Task<TerminalActionResponse> RequestOpenTabAsync(
        Guid userId, string path, string? prompt, string? machine, string? title, CancellationToken ct)
    {
        await WorkSelectionAsync(userId, ct);
        path = path.Trim();
        if (!BridgeRules.IsValidPath(path))
        {
            throw new BusinessException(ErrorCodes.TerminalPathInvalid);
        }

        var checkedPrompt = CheckPrompt(prompt);
        var checkedTitle = CheckTitle(title);
        var target = await ResolveMachineAsync(userId, machine, needsTerminal: true, ct);
        var lines = new List<string> { "🤖 Your Claude asks to open a terminal tab with Claude.", $"PC: {target.Name}", $"Folder: {Shorten(path)}" };
        if (checkedTitle is not null)
        {
            lines.Add($"Tab: {checkedTitle}");
        }

        if (checkedPrompt is not null)
        {
            lines.Add("Claude starts with:");
        }

        return await AskAsync(userId, lines, checkedPrompt, key => new PendingTerminalAction(
            key, userId, TerminalActionKind.OpenTab, target.Name, Expiry(), Path: path, Title: checkedTitle, Prompt: checkedPrompt), ct);
    }

    /// <summary>Asks to type <paramref name="text"/> into an existing tab, with the same rules as Work mode.</summary>
    public async Task<TerminalActionResponse> RequestSendAsync(Guid userId, string tabId, string text, string? machine, CancellationToken ct)
    {
        await WorkSelectionAsync(userId, ct);
        var checkedText = CheckPrompt(text) ?? throw new BusinessException(ErrorCodes.TerminalTextInvalid);
        var target = await ResolveMachineAsync(userId, machine, needsTerminal: true, ct);
        var tab = target.Tabs.FirstOrDefault(t => t.TabId == tabId) ?? throw new BusinessException(ErrorCodes.TerminalTabNotFound);
        var tabTitle = tab.Title.Length == 0 ? tab.TabId : tab.Title;
        var lines = new List<string> { "🤖 Your Claude asks to type into a terminal tab.", $"PC: {target.Name}", $"Tab: {tabTitle}", "Text:" };
        return await AskAsync(userId, lines, checkedText, key => new PendingTerminalAction(
            key, userId, TerminalActionKind.SendText, target.Name, Expiry(), TabId: tab.TabId, TabTitle: tabTitle, Text: checkedText), ct);
    }

    /// <summary>
    /// The user pressed confirm or cancel. <paramref name="key"/> comes from the chat, so it is looked up only
    /// among <paramref name="userId"/>'s own pending actions; an action is decided once, and never after it expired.
    /// </summary>
    public TerminalDecision Decide(Guid userId, string key, bool confirm)
    {
        if (!_pending.TryGetValue(key, out var action) || action.UserId != userId
            || !_pending.TryRemove(new KeyValuePair<string, PendingTerminalAction>(key, action)))
        {
            return new TerminalDecision(TerminalDecisionOutcome.NotFound, "This request is no longer valid.", Task.CompletedTask);
        }

        if (action.ExpiresAt <= time.GetUtcNow())
        {
            return new TerminalDecision(TerminalDecisionOutcome.NotFound, "This request expired. Nothing was done.", Task.CompletedTask);
        }

        if (!confirm)
        {
            return new TerminalDecision(TerminalDecisionOutcome.Cancelled, "Cancelled. Nothing was done.", Task.CompletedTask);
        }

        logger.LogInformation("User {UserId} confirmed terminal action {Kind} on machine {Machine}.", userId, action.Kind, action.Machine);
        return new TerminalDecision(TerminalDecisionOutcome.Started, "On it.", Task.Run(() => ExecuteAsync(action)));
    }

    /// <summary>
    /// Sends the confirmation: <paramref name="lines"/>, then <paramref name="text"/> shown whole, then the footer.
    /// When the text cannot be shown whole within <see cref="MaxMessageLength"/>, nothing is pending and the
    /// request is refused with <c>msnTerminalRequestTooLong</c>.
    /// </summary>
    private async Task<TerminalActionResponse> AskAsync(
        Guid userId, List<string> lines, string? text, Func<string, PendingTerminalAction> create, CancellationToken ct)
    {
        var message = ConfirmationText(lines, text) ?? throw new BusinessException(ErrorCodes.TerminalRequestTooLong);
        ForgetExpired();
        if (_pending.Values.Count(a => a.UserId == userId) >= MaxPendingPerUser)
        {
            throw new BusinessException(ErrorCodes.TerminalTooManyPending);
        }

        var key = NewKey();
        var action = create(key);
        _pending[key] = action;
        bool asked;
        try
        {
            asked = await confirmations.AskAsync(userId, key, message, ct);
        }
        catch
        {
            _pending.TryRemove(key, out _);
            throw;
        }

        if (!asked)
        {
            _pending.TryRemove(key, out _);
            throw new BusinessException(ErrorCodes.TerminalConfirmationUnavailable);
        }

        return new TerminalActionResponse(TerminalActionResponse.AwaitingConfirmation, action.Machine, key, action.Kind == TerminalActionKind.SendText ? null : action.Path,
            ExpiresAt: action.ExpiresAt);
    }

    private async Task ExecuteAsync(PendingTerminalAction action)
    {
        string? text;
        try
        {
            text = action.Kind switch
            {
                TerminalActionKind.Clone => await CloneAsync(action),
                TerminalActionKind.OpenTab => await OpenAsync(action, action.Path!),
                _ => await SendAsync(action),
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Terminal action {Kind} of user {UserId} failed.", action.Kind, action.UserId);
            text = "❌ That did not work: something went wrong on the server.";
        }

        if (text is null)
        {
            // The delivery outbox already told the user why the text waits.
            return;
        }

        try
        {
            await notifier.NotifyAsync(action.UserId, text, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Reporting terminal action {Kind} to user {UserId} failed.", action.Kind, action.UserId);
        }
    }

    private async Task<string> CloneAsync(PendingTerminalAction action)
    {
        var result = await relay.RequestAsync(action.UserId, action.Machine, BridgeCommand.CloneRepository(action.Url!), CloneTimeout, CancellationToken.None);
        if (!result.Ok)
        {
            var path = result.Path ?? action.Path;
            return result.Error == "repo_exists"
                ? $"❌ Not cloned: {path} on {action.Machine} already exists and is not empty."
                : $"❌ Could not clone {action.Url} on {action.Machine}: {Reason(action.Machine, result)}.";
        }

        var cloned = $"✅ Cloned {action.Url} into {result.Path ?? action.Path} on {action.Machine}.";
        return action.Open ? cloned + "\n" + await OpenAsync(action, result.Path ?? action.Path!) : cloned;
    }

    private async Task<string> OpenAsync(PendingTerminalAction action, string path)
    {
        var result = await relay.RequestAsync(action.UserId, action.Machine, BridgeCommand.OpenTab(path, action.Title, action.Prompt), TerminalTimeout, CancellationToken.None);
        return result.Ok
            ? $"✅ Opened a Claude tab in {path} on {action.Machine}."
            : $"❌ Could not open a tab in {path} on {action.Machine}: {Reason(action.Machine, result)}.";
    }

    /// <summary>
    /// Goes through the delivery outbox like chat text: typed in now when possible, else kept until the tab can take it
    /// (the outbox tells the user why; null then).
    /// </summary>
    private async Task<string?> SendAsync(PendingTerminalAction action)
    {
        var project = relay.GetMachines(action.UserId).FirstOrDefault(m => m.Name == action.Machine)?.Tabs.FirstOrDefault(t => t.TabId == action.TabId) is { } tab
            ? WorkspaceProjects.KeyOf(action.Machine, tab)
            : null;
        var delivery = await outbox.SendNowAsync(action.UserId, action.Machine, action.TabId!, project, action.Text!, CancellationToken.None);
        return delivery?.Status switch
        {
            null => $"❌ Could not type into {action.TabTitle} on {action.Machine}: too many texts are already waiting for your terminals (/queue lists them).",
            TerminalDeliveryStatus.Delivered => $"✅ Typed into {action.TabTitle} on {action.Machine}.",
            TerminalDeliveryStatus.Failed => $"❌ Could not type into {action.TabTitle} on {action.Machine}: the request is not valid.",
            _ => null,
        };
    }

    /// <summary>
    /// The target machine: the one named (among the user's own, ignoring case), else the selected machine
    /// when it is online (and has a terminal when one is needed), else the only online machine with a
    /// terminal, else (when no terminal is needed) the only online machine.
    /// </summary>
    private async Task<MachinePresence> ResolveMachineAsync(Guid userId, string? requested, bool needsTerminal, CancellationToken ct)
    {
        var machines = relay.GetMachines(userId);
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var named = FindMachine(machines, requested);
            if (!named.Online)
            {
                throw new BusinessException(ErrorCodes.TerminalMachineOffline);
            }

            return !needsTerminal || named.BridgeAvailable ? named : throw new BusinessException(ErrorCodes.TerminalNoTerminal);
        }

        var selected = (await SelectionAsync(userId, ct)).Machine;
        if (machines.FirstOrDefault(m => m.Name == selected && m.Online && (!needsTerminal || m.BridgeAvailable)) is { } current)
        {
            return current;
        }

        var withTerminal = machines.Where(m => m.Online && m.BridgeAvailable).ToList();
        if (withTerminal.Count == 1)
        {
            return withTerminal[0];
        }

        var online = machines.Where(m => m.Online).ToList();
        if (!needsTerminal && withTerminal.Count == 0 && online.Count == 1)
        {
            return online[0];
        }

        throw new BusinessException(ErrorCodes.TerminalNoMachine);
    }

    private static MachinePresence FindMachine(IReadOnlyList<MachinePresence> machines, string name) =>
        machines.FirstOrDefault(m => string.Equals(m.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new BusinessException(ErrorCodes.TerminalMachineNotFound);

    /// <summary>Text for a terminal: normalized like Work mode chat text, then checked against the protocol rules.</summary>
    private static string? CheckPrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return null;
        }

        var normalized = BridgeRules.NormalizeText(prompt).Trim('\n');
        if (BridgeRules.HasShellModeLine(normalized))
        {
            throw new BusinessException(ErrorCodes.TerminalShellModeNotAllowed);
        }

        if (normalized.Length > MaxPromptLength)
        {
            throw new BusinessException(ErrorCodes.TerminalRequestTooLong);
        }

        return BridgeRules.IsValidText(normalized) ? normalized : throw new BusinessException(ErrorCodes.TerminalTextInvalid);
    }

    private static string? CheckTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var trimmed = title.Trim();
        return BridgeRules.IsValidOpenTabTitle(trimmed) ? trimmed : throw new BusinessException(ErrorCodes.TerminalTitleInvalid);
    }

    /// <summary>
    /// The whole confirmation message, or null when <paramref name="text"/> cannot be shown whole in it. The
    /// fixed lines are bounded (machine and title by their rules, URL and folder by <see cref="Shorten"/>), so
    /// with them and the footer the message never exceeds <see cref="MaxMessageLength"/>.
    /// </summary>
    private static string? ConfirmationText(IReadOnlyList<string> lines, string? text)
    {
        var head = string.Join('\n', lines);
        var tail = "\n\n" + Footer;
        if (text is null)
        {
            return head + tail;
        }

        var (preview, complete) = Preview(text, MaxMessageLength - head.Length - tail.Length - 1);
        return complete ? head + "\n" + preview + tail : null;
    }

    /// <summary>
    /// <paramref name="text"/> as shown in a confirmation, each line prefixed with <c>│ </c>, in at most
    /// <paramref name="budget"/> characters. <c>Complete</c> is false when it does not fit: then as much as fits
    /// is shown (the start of a line too long to show whole) followed by a note saying how many lines and
    /// characters are not shown.
    /// </summary>
    public static (string Text, bool Complete) Preview(string text, int budget)
    {
        var all = text.Split('\n');
        var whole = string.Join('\n', all.Select(line => PreviewPrefix + line));
        if (whole.Length <= budget)
        {
            return (whole, true);
        }

        var room = Math.Max(0, budget - NoteReserve);
        var shown = new StringBuilder();
        var count = 0;
        foreach (var line in all)
        {
            var entry = (count == 0 ? string.Empty : "\n") + PreviewPrefix + line;
            if (shown.Length + entry.Length > room)
            {
                break;
            }

            shown.Append(entry);
            count++;
        }

        // The line that did not fit: show its start when there is room for some of it.
        var partial = false;
        var separator = count == 0 ? string.Empty : "\n";
        var left = room - shown.Length - separator.Length - PreviewPrefix.Length - 1;
        if (count < all.Length && left > 0)
        {
            var cut = char.IsHighSurrogate(all[count][left - 1]) ? left - 1 : left;
            shown.Append(separator).Append(PreviewPrefix).Append(all[count].AsSpan(0, cut)).Append('…');
            partial = true;
        }

        var hidden = all.Length - count - (partial ? 1 : 0);
        var note = partial
            ? $"{PreviewPrefix}… (the rest of that line and {hidden} more line(s) not shown, {text.Length} characters in all)"
            : $"{PreviewPrefix}… ({hidden} more line(s) not shown, {text.Length} characters in all)";
        return ((shown.Length == 0 ? string.Empty : shown + "\n") + note, false);
    }

    /// <summary>
    /// <paramref name="value"/> when at most <see cref="MaxShownLength"/> characters; otherwise its start and end
    /// around <c>…</c>, followed by its full length, in at most <see cref="MaxShownLength"/> characters.
    /// </summary>
    private static string Shorten(string value)
    {
        if (value.Length <= MaxShownLength)
        {
            return value;
        }

        var note = $" ({value.Length} characters)";
        var keep = MaxShownLength - note.Length - 1;
        var start = keep / 2;
        var end = keep - start;
        if (char.IsHighSurrogate(value[start - 1]))
        {
            start--;
        }

        if (char.IsLowSurrogate(value[^end]))
        {
            end--;
        }

        return string.Concat(value.AsSpan(0, start), "…", value.AsSpan(value.Length - end), note);
    }

    private static string Reason(string machine, BridgeCommandResult result) => result.Outcome switch
    {
        BridgeCommandOutcome.MachineOffline => $"{machine} is offline",
        BridgeCommandOutcome.NoBridge => $"no terminal is running on {machine}",
        BridgeCommandOutcome.Invalid => "the request is not valid",
        BridgeCommandOutcome.WorkDisabled => "Work is off (/workon turns it back on)",
        _ => result.Error switch
        {
            "timeout" => "the agent did not answer in time",
            "bridge_unavailable" => "the connection to the agent or the terminal broke",
            "not_found" => "the folder does not exist",
            "remote_disabled" => "remote control is turned off in that terminal",
            "unknown_tab" => "the tab is gone",
            "busy" => "Claude is busy in that tab",
            "no_claude" => "no Claude runs in that tab",
            "clone_failed" => "git could not clone it (check the URL and your access)",
            "invalid" => "the agent refused the request as invalid",
            _ => "the terminal reported an error",
        },
    };

    private static string StateName(BridgeTabState state) => state switch
    {
        BridgeTabState.Idle => "idle",
        BridgeTabState.Working => "working",
        BridgeTabState.Waiting => "waiting",
        _ => "none",
    };

    private DateTimeOffset Expiry() => time.GetUtcNow() + ConfirmationWindow;

    private void ForgetExpired()
    {
        var now = time.GetUtcNow();
        foreach (var (key, action) in _pending.ToArray())
        {
            if (action.ExpiresAt <= now)
            {
                _pending.TryRemove(new KeyValuePair<string, PendingTerminalAction>(key, action));
            }
        }
    }

    /// <summary>12 lowercase hex characters (48 random bits): short enough for a chat button, never guessable in 10 minutes.</summary>
    private static string NewKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    /// <summary>The user's selection; <c>msnWorkDisabled</c> when Work is off or the assistant is asleep.</summary>
    private async Task<GetSelectionResponse> WorkSelectionAsync(Guid userId, CancellationToken ct)
    {
        var selection = await SelectionAsync(userId, ct);
        return selection.WorkOn ? selection : throw new BusinessException(ErrorCodes.WorkDisabled);
    }

    private async Task<GetSelectionResponse> SelectionAsync(Guid userId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IGetSelectionHandler>().ExecuteAsync(ct, new GetSelectionRequest(userId));
    }
}
