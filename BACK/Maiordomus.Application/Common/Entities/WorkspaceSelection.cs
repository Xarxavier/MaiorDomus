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
/// </summary>
public class WorkspaceSelection
{
    public Guid UserId { get; set; }
    public WorkspaceMode Mode { get; set; }
    public string? Machine { get; set; }
    public string? TabId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
