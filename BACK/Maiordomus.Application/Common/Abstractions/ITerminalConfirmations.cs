namespace Maiordomus.Application.Common.Abstractions;

/// <summary>
/// Asks the user, on their own chat, to confirm an action their Claude requested on one of their
/// machines (clone a repository, open or type into a terminal tab). Chat content reaching Claude is
/// untrusted, so these actions never run on Claude's word alone: the user presses a button first.
/// Implemented by the chat adapter (Telegram); the answer comes back through
/// <c>TerminalActions.DecideAsync</c> with <paramref name="actionKey"/>.
/// </summary>
public interface ITerminalConfirmations
{
    /// <summary>Shows <paramref name="text"/> with a confirm and a cancel button; false when the user has no chat to ask on.</summary>
    Task<bool> AskAsync(Guid userId, string actionKey, string text, CancellationToken ct);
}
