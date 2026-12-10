namespace Maiordomus.Application.Common.Entities;

/// <summary>What a user's chat is driving: Assistant mode (the restricted Claude the agent runs) or Work mode (a terminal tab).</summary>
public enum WorkspaceMode
{
    Assistant,
    Work,
}

/// <summary>
/// The user's chat selection, one row per user: mode, machine and terminal tab. Persisted so a server
/// restart does not silently switch a user from driving a tab back to the assistant. Names are kept
/// as text and resolved against the live machines of the same user every time they are used.
/// <see cref="WorkEnabled"/> and <see cref="Asleep"/> are the user's switches for all their machines:
/// with Work off no terminal machinery runs, and asleep the agents stay disconnected (Work is off too).
/// </summary>
public class WorkspaceSelection
{
    public Guid UserId { get; set; }
    public WorkspaceMode Mode { get; set; }
    public string? Machine { get; set; }
    public string? TabId { get; set; }

    /// <summary>False after <c>/workoff</c>: the agents stop their terminal bridges and nothing reaches a terminal.</summary>
    public bool WorkEnabled { get; set; } = true;

    /// <summary>True after <c>/sleep</c>: the agents disconnect and only poll until <c>/wake</c>; chat messages are not queued.</summary>
    public bool Asleep { get; set; }

    /// <summary>
    /// Whether the user's own prompts, typed at the computer in a terminal tab, are shown in chat before Claude's reply
    /// (<c>/echo on</c>, <c>/echo off</c>; on by default).
    /// </summary>
    public bool EchoPrompts { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; }
}
