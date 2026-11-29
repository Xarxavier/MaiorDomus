namespace Maiordomus.Agent.Protocol;

/// <summary>A frame received from the server over the agent WebSocket (see docs/ARCHITECTURE.md).</summary>
internal abstract record ServerFrame;

/// <summary>Asks the agent to run one prompt. A null session id means "start a new Claude session".</summary>
internal sealed record PromptFrame(string Id, string ConversationId, string Text, string? SessionId) : ServerFrame;

/// <summary>Tells the agent the user started a fresh conversation (e.g. Telegram <c>/new</c>).</summary>
internal sealed record ResetFrame(string ConversationId) : ServerFrame;

/// <summary>Liveness probe; the agent must answer with <see cref="PongFrame"/>.</summary>
internal sealed record PingFrame : ServerFrame;

/// <summary>A frame the agent sends to the server.</summary>
internal abstract record AgentFrame;

/// <summary>First frame after connecting, so the server can show which versions are running.</summary>
internal sealed record HelloFrame(string AgentVersion, string ClaudeVersion) : AgentFrame;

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
