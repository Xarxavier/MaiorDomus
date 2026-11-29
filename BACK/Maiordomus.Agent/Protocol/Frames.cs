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
}

/// <summary>
/// A request for a terminal tab (<c>bridge_send_text</c>, <c>bridge_clear</c>, <c>bridge_answer</c>,
/// <c>bridge_focus</c>). Fields are not validated here: an invalid command still gets a
/// <see cref="BridgeResultFrame"/> with <c>invalid</c>, so the server learns why nothing happened.
/// </summary>
internal sealed record BridgeCommandFrame(string Id, BridgeCommandKind Kind, string TabId, string? Text, string? Choice) : ServerFrame;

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

/// <summary>One terminal tab as the agent forwards it. The working directory stays on this machine.</summary>
internal sealed record TerminalTab(string TabId, string Title, string State, bool Focused, bool Remote, string? Reason);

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

/// <summary>Outcome of a <see cref="BridgeCommandFrame"/>; <see cref="Error"/> is a protocol error code when not ok.</summary>
internal sealed record BridgeResultFrame(string Id, bool Ok, string? Error) : AgentFrame;
