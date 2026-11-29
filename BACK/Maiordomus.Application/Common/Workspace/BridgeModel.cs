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
/// One terminal tab as the server keeps it: only what the dashboard shows. The working directory the
/// terminal reports stays on the user's machine.
/// </summary>
public sealed record BridgeTab(string TabId, string Title, BridgeTabState State, bool Focused, bool Remote, string? Reason);

/// <summary>
/// One of the user's machines as the relay sees it. <see cref="BridgeAvailable"/> is true once the
/// agent reported terminal tabs on its current connection: only then can Work mode drive it.
/// </summary>
public sealed record MachinePresence(
    string Name,
    bool Online,
    DateTimeOffset LastSeenAt,
    string? AgentVersion,
    bool BridgeAvailable,
    IReadOnlyList<BridgeTab> Tabs);

public enum BridgeCommandKind
{
    SendText,
    Clear,
    Answer,
    Focus,
}

/// <summary>A request for a terminal tab, sent through the agent of one machine.</summary>
public sealed record BridgeCommand(BridgeCommandKind Kind, string TabId, string? Text = null, string? Choice = null)
{
    public static BridgeCommand SendText(string tabId, string text) => new(BridgeCommandKind.SendText, tabId, Text: text);

    public static BridgeCommand Clear(string tabId) => new(BridgeCommandKind.Clear, tabId);

    public static BridgeCommand Answer(string tabId, string choice) => new(BridgeCommandKind.Answer, tabId, Choice: choice);

    public static BridgeCommand Focus(string tabId) => new(BridgeCommandKind.Focus, tabId);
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
}

/// <summary>A Claude turn ended in a tab (<c>working</c> → <c>idle</c>); <see cref="Text"/> is its last assistant text.</summary>
public sealed record BridgeTurnFinished(string Machine, string TabId, string Title, long DurationMs, string Text);

public sealed record BridgeOption(string Choice, string Label);

/// <summary>Claude started waiting for the user in a tab (permission or question).</summary>
public sealed record BridgeNeedsYou(string Machine, string TabId, string Title, string Reason, IReadOnlyList<BridgeOption> Options);

/// <summary>The terminal (or the agent) refused a command; <see cref="Error"/> is one of <see cref="BridgeRules.ErrorCodes"/>.</summary>
public sealed record BridgeCommandFailed(string Machine, string TabId, BridgeCommandKind Kind, string Error);
