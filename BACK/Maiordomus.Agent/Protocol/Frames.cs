namespace Maiordomus.Agent.Protocol;

/// <summary>A frame received from the server over the agent WebSocket (see docs/ARCHITECTURE.md).</summary>
internal abstract record ServerFrame;

/// <summary>Asks the agent to run one prompt. A null session id means "start a new Claude session".</summary>
/// <param name="SessionTainted">The server's record that the session has had email content (<c>"sessionTainted": true</c>).</param>
internal sealed record PromptFrame(string Id, string ConversationId, string Text, string? SessionId, bool SessionTainted = false) : ServerFrame;

/// <summary>Tells the agent the user started a fresh conversation (e.g. Telegram <c>/new</c>).</summary>
internal sealed record ResetFrame(string ConversationId) : ServerFrame;

/// <summary>Liveness probe; the agent must answer with <see cref="PongFrame"/>.</summary>
internal sealed record PingFrame : ServerFrame;

/// <summary>
/// <c>work_enabled</c> / <c>work_disabled</c>: whether this machine may run its terminal bridges. The server sends
/// it on every connect and whenever the user turns Work on or off (<c>/workon</c>, <c>/workoff</c>).
/// </summary>
internal sealed record WorkStateFrame(bool Enabled) : ServerFrame;

/// <summary>
/// <c>sleep</c>: the user put the assistant to sleep. The agent stops everything, closes the connection and only
/// polls <c>GET /api/agent/state</c> until it is awake again. The server closes the socket right after it.
/// </summary>
internal sealed record SleepFrame : ServerFrame;

/// <summary>
/// <c>cancel</c>: the user stopped the turn of prompt <see cref="Id"/>. Handled at once, beside the running turn: a running
/// prompt has its Claude process killed, a queued one is dropped, and either is answered with
/// <see cref="ErrorFrame.ClaudeCancelled"/>. An unknown or already answered id is ignored.
/// </summary>
internal sealed record CancelFrame(string Id) : ServerFrame;

internal enum BridgeCommandKind
{
    SendText,
    Clear,
    Answer,
    Focus,

    /// <summary>Open a new tab in <see cref="BridgeCommandFrame.Cwd"/>; the first prompt is <see cref="BridgeCommandFrame.Text"/>.</summary>
    OpenTab,

    /// <summary>Read the tab's last assistant text; answered with <see cref="BridgeResultFrame.Text"/>.</summary>
    LastReply,
}

/// <summary>
/// A request for a terminal (<c>bridge_send_text</c>, <c>bridge_clear</c>, <c>bridge_answer</c>,
/// <c>bridge_focus</c>, <c>bridge_open_tab</c>, <c>bridge_last_reply</c>). Fields are not validated here: an invalid command still
/// gets a <see cref="BridgeResultFrame"/> with <c>invalid</c>, so the server learns why nothing happened.
/// <c>bridge_open_tab</c> carries no tab id (empty) and its <c>prompt</c> in <see cref="Text"/>.
/// <see cref="DeliveryId"/> is the server's id of a <c>bridge_send_text</c>, passed to terminals that support it.
/// </summary>
internal sealed record BridgeCommandFrame(
    string Id,
    BridgeCommandKind Kind,
    string TabId,
    string? Text,
    string? Choice,
    string? Cwd = null,
    string? Title = null,
    bool Claude = false,
    string? DeliveryId = null) : ServerFrame;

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
/// <param name="Capabilities">
/// Optional protocol features this agent supports (<c>"capabilities"</c>); the server sends <see cref="CancelFrame"/> only to an
/// agent announcing <c>cancel</c>. Absent means none, as for older agents.
/// </param>
internal sealed record HelloFrame(string AgentVersion, string ClaudeVersion, string? Machine = null, IReadOnlyList<string>? Capabilities = null)
    : AgentFrame
{
    /// <summary>What this build supports: <see cref="CancelFrame"/> and <see cref="ProgressFrame"/>.</summary>
    public static readonly IReadOnlyList<string> AgentCapabilities = ["cancel", "progress"];
}

/// <summary>Claude's answer to a prompt, with the session it used so the server can resume it next time.</summary>
/// <param name="Tainted">Sent as <c>"tainted": true</c> only when set, so the frame is unchanged for clean runs.</param>
internal sealed record ReplyFrame(string Id, string Text, string SessionId, bool Tainted = false) : AgentFrame;

/// <summary>A prompt could not be answered; <see cref="Message"/> is a stable <c>msn*</c> code, never raw output.</summary>
internal sealed record ErrorFrame(string Id, string Message, bool Tainted = false) : AgentFrame
{
    public const string ClaudeFailed = "msnAgentClaudeFailed";
    public const string ClaudeTimeout = "msnAgentClaudeTimeout";
    public const string ClaudeOutputTooLarge = "msnAgentClaudeOutputTooLarge";

    /// <summary>The user stopped the turn (<see cref="CancelFrame"/>).</summary>
    public const string ClaudeCancelled = "msnAgentClaudeCancelled";
}

internal sealed record PongFrame : AgentFrame;

/// <summary>
/// <c>progress</c>: Claude started using tool <see cref="Tool"/> while answering prompt <see cref="Id"/>. Carries the tool's
/// name only, never Claude's text nor the tool's input, and only a name that passes <see cref="IsRelayableTool"/>.
/// </summary>
internal sealed partial record ProgressFrame(string Id, string Tool) : AgentFrame
{
    public const int MaxToolLength = 128;

    public static bool IsRelayableTool(string tool) => tool.Length is > 0 and <= MaxToolLength && ToolName().IsMatch(tool);

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9_.:-]+\z")]
    private static partial System.Text.RegularExpressions.Regex ToolName();
}

/// <summary>
/// One terminal tab as the agent forwards it. <see cref="Cwd"/> (cut to 1 024 characters) lets the user's
/// own Claude find and open folders through the terminal tools; the session id stays on this machine.
/// <see cref="DeliveryIds"/> is true when the tab's terminal advertised <c>delivery_id</c> in its hello: it
/// types a <c>send_text</c> with a known <c>deliveryId</c> at most once, so the server may retry it safely.
/// </summary>
internal sealed record TerminalTab(
    string TabId, string Title, string State, bool Focused, bool Remote, string? Reason, string? Cwd = null, string? Project = null, bool DeliveryIds = false);

/// <summary>All tabs of every connected terminal; <see cref="Bridges"/> 0 means no terminal is reachable any more.</summary>
internal sealed record BridgeTabsFrame(string Machine, int Bridges, IReadOnlyList<TerminalTab> Tabs) : AgentFrame;

internal sealed record BridgeTurnFinishedFrame(string Machine, string TabId, string Title, long DurationMs, string Text) : AgentFrame;

internal sealed record BridgeOptionItem(string Choice, string Label);

/// <summary>The terminal typed a text but skipped its Enter because a prompt opened (<c>send_dropped</c>); the delivery id when it said one.</summary>
internal sealed record BridgeSendDroppedFrame(string Machine, string TabId, string Title, string? DeliveryId) : AgentFrame;

internal sealed record BridgeNeedsYouFrame(string Machine, string TabId, string Title, string Reason, IReadOnlyList<BridgeOptionItem> Options) : AgentFrame
{
    public bool Equals(BridgeNeedsYouFrame? other) =>
        other is not null && (Machine, TabId, Title, Reason) == (other.Machine, other.TabId, other.Title, other.Reason) && Options.SequenceEqual(other.Options);

    public override int GetHashCode() => HashCode.Combine(Machine, TabId, Title, Reason);
}

/// <summary>
/// Outcome of a <see cref="BridgeCommandFrame"/> or <see cref="WorkspaceCommandFrame"/>; <see cref="Error"/> is a
/// protocol error code when not ok. <see cref="Path"/> (a clone's folder, also with <c>repo_exists</c>),
/// <see cref="Exists"/>, <see cref="TabId"/> (a new tab) and <see cref="Text"/> (a tab's last reply) go in the frame's
/// <c>result</c> object.
/// </summary>
internal sealed record BridgeResultFrame(string Id, bool Ok, string? Error, string? Path = null, string? TabId = null, bool? Exists = null, string? Text = null) : AgentFrame;
