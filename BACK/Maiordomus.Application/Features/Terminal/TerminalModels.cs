namespace Maiordomus.Application.Features.Terminal;

/// <summary>The user's machines and their terminal tabs, as the <c>terminal_tabs</c> tool returns them.</summary>
public sealed record TerminalTabsResponse(IReadOnlyList<TerminalMachineItem> Machines);

/// <param name="Selected">The machine the user selected in chat (the default target of the terminal tools when online).</param>
/// <param name="Terminal">True when a terminal is reachable on it: only then can tabs be opened or typed into.</param>
public sealed record TerminalMachineItem(string Name, bool Online, bool Selected, bool Terminal, IReadOnlyList<TerminalTabItem> Tabs);

/// <param name="State"><c>none</c> (no Claude), <c>idle</c>, <c>working</c> or <c>waiting</c> (needs the user; see <paramref name="Reason"/>).</param>
/// <param name="Cwd">The tab's working directory on that machine, when the agent reports it.</param>
public sealed record TerminalTabItem(string TabId, string Title, string State, bool Focused, bool Remote, string? Cwd, string? Reason);

/// <summary>
/// What an acting tool returns. <see cref="Status"/> is <c>awaiting_confirmation</c> (the user must press
/// the button sent to their chat; <see cref="Id"/> names the request) or <c>already_exists</c> for a clone
/// whose folder is taken (<see cref="Code"/> <c>msnRepoAlreadyExists</c>, <see cref="Path"/> the existing folder,
/// which can be opened with <c>terminal_open_tab</c>).
/// </summary>
public sealed record TerminalActionResponse(
    string Status,
    string Machine,
    string? Id = null,
    string? Path = null,
    string? Code = null,
    DateTimeOffset? ExpiresAt = null)
{
    public const string AwaitingConfirmation = "awaiting_confirmation";
    public const string AlreadyExists = "already_exists";
}

public enum TerminalActionKind
{
    Clone,
    OpenTab,
    SendText,

    /// <summary>Install the terminal's latest version; it restarts the user's terminal.</summary>
    UpdateTerminal,
}

/// <summary>An action waiting for the user's button press. Everything shown and executed is fixed here, at request time.</summary>
public sealed record PendingTerminalAction(
    string Key,
    Guid UserId,
    TerminalActionKind Kind,
    string Machine,
    DateTimeOffset ExpiresAt,
    string? Url = null,
    string? Path = null,
    string? Title = null,
    string? Prompt = null,
    bool Open = false,
    string? TabId = null,
    string? TabTitle = null,
    string? Text = null,
    string? Instance = null);

public enum TerminalDecisionOutcome
{
    /// <summary>Confirmed: the action runs in the background and its result is posted to the chat.</summary>
    Started,
    Cancelled,

    /// <summary>No pending action of this user has that key: unknown, already decided, someone else's, or expired.</summary>
    NotFound,
}

/// <param name="Text">Short text for the button press answer.</param>
/// <param name="Completion">Finishes when a started action has run and its result was posted; completed otherwise.</param>
public sealed record TerminalDecision(TerminalDecisionOutcome Outcome, string Text, Task Completion);
