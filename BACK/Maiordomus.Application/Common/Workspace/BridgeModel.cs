namespace Maiordomus.Application.Common.Workspace;

/// <summary>What a terminal tab's Claude is doing (docs/TERMINAL-BRIDGE.md, "Tab model").</summary>
public enum BridgeTabState
{
    /// <summary>No Claude runs in the tab.</summary>
    None,
    Idle,
    Working,

    /// <summary>Claude waits for the user: a permission or a question.</summary>
    Waiting,
}

/// <summary>
/// One terminal tab as the server keeps it. <see cref="Cwd"/> is the tab's working directory on the
/// user's machine (cut to <see cref="BridgeRules.MaxPathLength"/>): it is never shown on the dashboard,
/// only returned to the user's own Claude by the <c>terminal_tabs</c> tool. Null from agents that do not report it.
/// <see cref="Project"/> is the normalized git remote of that folder (<c>host/path</c>, see <see cref="BridgeRules.IsValidProject"/>):
/// the same repository open on several machines is one project. Null when unknown. <see cref="DeliveryIds"/> is true when
/// the tab's terminal types a <c>send_text</c> with a known delivery id at most once, so a timed-out send may be retried.
/// </summary>
public sealed record BridgeTab(
    string TabId, string Title, BridgeTabState State, bool Focused, bool Remote, string? Reason, string? Cwd = null, string? Project = null, bool DeliveryIds = false);

/// <summary>
/// One of the user's machines as the relay sees it. <see cref="BridgeAvailable"/> is true once the
/// agent reported terminal tabs on its current connection: only then can Work mode drive it.
/// <see cref="CanUpdateTerminal"/> is true when the connected agent announced the <c>terminal_update</c> capability
/// (agent 0.7.0): only then does it answer the terminal update commands.
/// </summary>
public sealed record MachinePresence(
    string Name,
    bool Online,
    DateTimeOffset LastSeenAt,
    string? AgentVersion,
    bool BridgeAvailable,
    IReadOnlyList<BridgeTab> Tabs,
    bool CanUpdateTerminal = false);

public enum BridgeCommandKind
{
    SendText,
    Clear,
    Answer,
    Focus,

    /// <summary>Open a new terminal tab in a folder, with Claude started and an optional first prompt (<see cref="BridgeCommand.Text"/>).</summary>
    OpenTab,

    /// <summary>Ask the agent where it would clone a repository and whether that folder is taken; changes nothing.</summary>
    ResolveClone,

    /// <summary>Clone a git repository into the agent's projects folder.</summary>
    Clone,

    /// <summary>Ask a tab for the last assistant text of its Claude session (<see cref="BridgeCommandResult.Text"/>); changes nothing.</summary>
    LastReply,

    /// <summary>
    /// Ask the terminal instance <see cref="BridgeCommand.Instance"/> to install its latest version (<c>install_update</c>); answered
    /// with <see cref="BridgeCommandResult.Update"/>, or <c>target_changed</c> when that instance is gone. It restarts the user's
    /// terminal, so it only runs after the user confirmed it in chat.
    /// </summary>
    InstallUpdate,

    /// <summary>Ask the agent which terminal an update would go to (<see cref="BridgeCommandResult.Target"/>); changes nothing.</summary>
    UpdateTarget,
}

/// <summary>
/// A request sent through the agent of one machine: for a terminal tab (<see cref="TabId"/>), for a new
/// tab (<see cref="Cwd"/>, <see cref="Title"/>, first prompt in <see cref="Text"/>) or for a repository
/// (<see cref="Url"/>). Commands that do not target an existing tab carry an empty <see cref="TabId"/>.
/// </summary>
public sealed record BridgeCommand(
    BridgeCommandKind Kind,
    string TabId,
    string? Text = null,
    string? Choice = null,
    string? Cwd = null,
    string? Title = null,
    string? Url = null,
    string? DeliveryId = null,
    string? Instance = null)
{
    /// <param name="deliveryId">The outbox delivery id, so a terminal that supports it types the text at most once.</param>
    public static BridgeCommand SendText(string tabId, string text, string? deliveryId = null) =>
        new(BridgeCommandKind.SendText, tabId, Text: text, DeliveryId: deliveryId);

    public static BridgeCommand Clear(string tabId) => new(BridgeCommandKind.Clear, tabId);

    public static BridgeCommand Answer(string tabId, string choice) => new(BridgeCommandKind.Answer, tabId, Choice: choice);

    public static BridgeCommand Focus(string tabId) => new(BridgeCommandKind.Focus, tabId);

    public static BridgeCommand OpenTab(string cwd, string? title, string? prompt) =>
        new(BridgeCommandKind.OpenTab, string.Empty, Text: prompt, Cwd: cwd, Title: title);

    public static BridgeCommand ResolveClone(string url) => new(BridgeCommandKind.ResolveClone, string.Empty, Url: url);

    public static BridgeCommand CloneRepository(string url) => new(BridgeCommandKind.Clone, string.Empty, Url: url);

    public static BridgeCommand LastReply(string tabId) => new(BridgeCommandKind.LastReply, tabId);

    /// <param name="instance">The terminal instance the user confirmed (<see cref="BridgeUpdateTarget.Instance"/>).</param>
    public static BridgeCommand InstallUpdate(string instance) => new(BridgeCommandKind.InstallUpdate, string.Empty, Instance: instance);

    public static BridgeCommand UpdateTarget() => new(BridgeCommandKind.UpdateTarget, string.Empty);

    /// <summary>True for commands a terminal carries out (so the machine needs one); clones are the agent's own work.</summary>
    public bool NeedsTerminal => Kind is not (BridgeCommandKind.ResolveClone or BridgeCommandKind.Clone);
}

public enum BridgeCommandOutcome
{
    /// <summary>Handed to the agent; a failure comes back later as <see cref="BridgeCommandFailed"/>.</summary>
    Sent,
    MachineOffline,

    /// <summary>The machine is online but its agent reports no terminal.</summary>
    NoBridge,

    /// <summary>The command breaks the protocol limits (tab id, text, choice); nothing was sent.</summary>
    Invalid,

    /// <summary>The user turned Work off (<c>/workoff</c> or <c>/sleep</c>); nothing was sent.</summary>
    WorkDisabled,
}

/// <summary>
/// What came back for a command the caller waited for. An <see cref="Outcome"/> other than
/// <see cref="BridgeCommandOutcome.Sent"/> means nothing was sent. When sent, <see cref="Ok"/> and
/// <see cref="Error"/> (one of <see cref="BridgeRules.ErrorCodes"/>) are the agent's answer, or <c>timeout</c>
/// / <c>bridge_unavailable</c> when none came. <see cref="Path"/> is a clone's folder (also with
/// <c>repo_exists</c>), <see cref="Exists"/> whether that folder is already taken, <see cref="TabId"/> a new tab,
/// <see cref="Text"/> a tab's last assistant text (<see cref="BridgeCommandKind.LastReply"/>), <see cref="Update"/> what a
/// terminal said to <see cref="BridgeCommandKind.InstallUpdate"/>.
/// </summary>
public sealed record BridgeCommandResult(
    BridgeCommandOutcome Outcome,
    bool Ok,
    string? Error = null,
    string? Path = null,
    string? TabId = null,
    bool Exists = false,
    string? Text = null,
    BridgeUpdate? Update = null,
    BridgeUpdateTarget? Target = null)
{
    public static BridgeCommandResult NotSent(BridgeCommandOutcome outcome) => new(outcome, false);

    public static BridgeCommandResult Failed(string error) => new(BridgeCommandOutcome.Sent, false, error);
}

/// <summary>
/// A terminal's answer to <c>install_update</c> (docs/TERMINAL-BRIDGE.md). <see cref="Status"/> is one of
/// <see cref="Installing"/>, <see cref="UpToDate"/> or <see cref="InProgress"/>. Versions come from the user's machine:
/// each is null unless it passed <see cref="BridgeRules.IsValidVersion"/>. <see cref="From"/> and <see cref="To"/> are the
/// versions of an install (<see cref="To"/> also of one in progress), <see cref="Version"/> the current one when up to date.
/// <see cref="AutoRestart"/> is true only when the terminal said it restarts on its own (<c>restart: "auto"</c>); otherwise
/// it installed and waits for the user to confirm the restart on that machine.
/// </summary>
public sealed record BridgeUpdate(string Status, string? From = null, string? To = null, string? Version = null, bool AutoRestart = false)
{
    public const string Installing = "installing";
    public const string UpToDate = "up_to_date";
    public const string InProgress = "in_progress";

    public static bool IsKnownStatus(string? status) => status is Installing or UpToDate or InProgress;
}

/// <summary>
/// The terminal an update would go to, as the agent reports it: <see cref="Instance"/> (its process id, see
/// <see cref="BridgeRules.IsValidInstance"/>), <see cref="App"/> (checked by <see cref="BridgeRules.IsValidApp"/>, else
/// <c>terminal</c>), <see cref="Version"/> (null unless valid) and whether it is the window with the focused tab (else the most recent).
/// </summary>
public sealed record BridgeUpdateTarget(string Instance, string App, string? Version, bool Focused);

/// <summary>
/// What the agent reports about an update it asked terminal <see cref="Instance"/> for. Final: <see cref="Updated"/> (a terminal of
/// that app is back on <see cref="Version"/>) or <see cref="SameVersion"/> (back but still on <see cref="Version"/>). Gentle:
/// <see cref="NotRestarted"/> (it was to restart by itself and kept its connection) and <see cref="NotReturned"/> (it closed for the
/// update and has not come back). <see cref="Version"/> is checked by <see cref="BridgeRules.IsValidVersion"/>.
/// </summary>
public sealed record BridgeTerminalUpdated(string Machine, string Instance, string Status, string? Version)
{
    public const string Updated = "updated";
    public const string SameVersion = "same_version";
    public const string NotRestarted = "not_restarted";
    public const string NotReturned = "not_returned";

    public static bool IsKnownStatus(string? status) => status is Updated or SameVersion or NotRestarted or NotReturned;

    /// <summary>The update is over: no further notice about it is shown.</summary>
    public bool IsFinal => Status is Updated or SameVersion;
}

/// <summary>
/// A Claude turn ended in a tab (<c>working</c> → <c>idle</c>); <see cref="Text"/> is its last assistant text.
/// <see cref="Prompt"/> is the user message that started the turn, when the terminal reported it (<c>turn_prompt</c>).
/// </summary>
public sealed record BridgeTurnFinished(string Machine, string TabId, string Title, long DurationMs, string Text, BridgeTurnPrompt? Prompt = null);

/// <summary>
/// The user message that started a finished turn, as the terminal reported it: plain text (cleaned, at most
/// <see cref="BridgeRules.MaxPromptLength"/> characters), whether the terminal cut it, where it was typed
/// (<see cref="Terminal"/> or <see cref="Bridge"/>, a <c>send_text</c> from chat) and the delivery id when known.
/// </summary>
public sealed record BridgeTurnPrompt(string Text, bool Truncated, string Source, string? DeliveryId = null)
{
    /// <summary>Typed by the user in the terminal itself.</summary>
    public const string Terminal = "terminal";

    /// <summary>Came from a <c>send_text</c> request: the user wrote it in chat.</summary>
    public const string Bridge = "bridge";

    public static bool IsKnownSource(string? source) => source is Terminal or Bridge;
}

public sealed record BridgeOption(string Choice, string Label);

/// <summary>Claude started waiting for the user in a tab (permission or question).</summary>
public sealed record BridgeNeedsYou(string Machine, string TabId, string Title, string Reason, IReadOnlyList<BridgeOption> Options);

/// <summary>The terminal (or the agent) refused a command; <see cref="Error"/> is one of <see cref="BridgeRules.ErrorCodes"/>.</summary>
public sealed record BridgeCommandFailed(string Machine, string TabId, BridgeCommandKind Kind, string Error);

/// <summary>
/// The terminal typed text into a tab but did not press its delayed Enter, because a prompt opened meanwhile
/// (bridge event <c>send_dropped</c>): the text sits unsent in Claude's input box. <see cref="DeliveryId"/> names the
/// outbox delivery when the terminal reported it.
/// </summary>
public sealed record BridgeSendDropped(string Machine, string TabId, string Title, string? DeliveryId = null);
