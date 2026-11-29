namespace Maiordomus.Agent.Protocol;

/// <summary>A frame received from the server over the agent WebSocket (see docs/ARCHITECTURE.md).</summary>
internal abstract record ServerFrame;

/// <summary>Asks the agent to run one prompt. A null session id means "start a new Claude session".</summary>
internal sealed record PromptFrame(string Id, string ConversationId, string Text, string? SessionId) : ServerFrame;

/// <summary>Tells the agent the user started a fresh conversation (e.g. Telegram <c>/new</c>).</summary>
internal sealed record ResetFrame(string ConversationId) : ServerFrame;

/// <summary>Liveness probe; the agent must answer with <see cref="PongFrame"/>.</summary>
internal sealed record PingFrame : ServerFrame;

internal enum BridgeCommandKind
{
    SendText,
    Clear,
    Answer,
    Focus,

    /// <summary>Open a new tab in <see cref="BridgeCommandFrame.Cwd"/>; the first prompt is <see cref="BridgeCommandFrame.Text"/>.</summary>
    OpenTab,
}

/// <summary>
/// A request for a terminal (<c>bridge_send_text</c>, <c>bridge_clear</c>, <c>bridge_answer</c>,
/// <c>bridge_focus</c>, <c>bridge_open_tab</c>). Fields are not validated here: an invalid command still
/// gets a <see cref="BridgeResultFrame"/> with <c>invalid</c>, so the server learns why nothing happened.
/// <c>bridge_open_tab</c> carries no tab id (empty) and its <c>prompt</c> in <see cref="Text"/>.
/// </summary>
internal sealed record BridgeCommandFrame(
    string Id,
    BridgeCommandKind Kind,
    string TabId,
    string? Text,
    string? Choice,
    string? Cwd = null,
    string? Title = null,
    bool Claude = false) : ServerFrame;

internal enum WorkspaceCommandKind
{
    /// <summary>Say where the repository would be cloned and whether that folder is taken; changes nothing.</summary>
    Resolve,
    Clone,
}

/// <summary><c>workspace_resolve</c> / <c>workspace_clone</c>: a git repository for this machine's projects folder.</summary>
internal sealed record WorkspaceCommandFrame(string Id, WorkspaceCommandKind Kind, string Url) : ServerFrame;

/// <summary>A frame the agent sends to the server.</summary>
internal abstract record AgentFrame;

/// <summary>First frame after connecting, so the server can show which versions run on which machine.</summary>
internal sealed record HelloFrame(string AgentVersion, string ClaudeVersion, string? Machine = null) : AgentFrame;

/// <summary>Claude's answer to a prompt, with the session it used so the server can resume it next time.</summary>
internal sealed record ReplyFrame(string Id, string Text, string SessionId) : AgentFrame;

/// <summary>A prompt could not be answered; <see cref="Message"/> is a stable <c>msn*</c> code, never raw output.</summary>
internal sealed record ErrorFrame(string Id, string Message) : AgentFrame
{
    public const string ClaudeFailed = "msnAgentClaudeFailed";
    public const string ClaudeTimeout = "msnAgentClaudeTimeout";
    public const string ClaudeOutputTooLarge = "msnAgentClaudeOutputTooLarge";
}

internal sealed record PongFrame : AgentFrame;

/// <summary>
/// One terminal tab as the agent forwards it. <see cref="Cwd"/> (cut to 1 024 characters) lets the user's
/// own Claude find and open folders through the terminal tools; the session id stays on this machine.
/// </summary>
internal sealed record TerminalTab(string TabId, string Title, string State, bool Focused, bool Remote, string? Reason, string? Cwd = null);

/// <summary>All tabs of every connected terminal; <see cref="Bridges"/> 0 means no terminal is reachable any more.</summary>
internal sealed record BridgeTabsFrame(string Machine, int Bridges, IReadOnlyList<TerminalTab> Tabs) : AgentFrame;

internal sealed record BridgeTurnFinishedFrame(string Machine, string TabId, string Title, long DurationMs, string Text) : AgentFrame;

internal sealed record BridgeOptionItem(string Choice, string Label);

internal sealed record BridgeNeedsYouFrame(string Machine, string TabId, string Title, string Reason, IReadOnlyList<BridgeOptionItem> Options) : AgentFrame
{
    public bool Equals(BridgeNeedsYouFrame? other) =>
        other is not null && (Machine, TabId, Title, Reason) == (other.Machine, other.TabId, other.Title, other.Reason) && Options.SequenceEqual(other.Options);

    public override int GetHashCode() => HashCode.Combine(Machine, TabId, Title, Reason);
}

/// <summary>
/// Outcome of a <see cref="BridgeCommandFrame"/> or <see cref="WorkspaceCommandFrame"/>; <see cref="Error"/> is a
/// protocol error code when not ok. <see cref="Path"/> (a clone's folder, also with <c>repo_exists</c>),
/// <see cref="Exists"/> and <see cref="TabId"/> (a new tab) go in the frame's <c>result</c> object.
/// </summary>
internal sealed record BridgeResultFrame(string Id, bool Ok, string? Error, string? Path = null, string? TabId = null, bool? Exists = null) : AgentFrame;
