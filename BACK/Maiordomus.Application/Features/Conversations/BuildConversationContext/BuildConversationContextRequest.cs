namespace Maiordomus.Application.Features.Conversations.BuildConversationContext;

/// <param name="UserId">The conversation's owner; every query is scoped by it.</param>
/// <param name="CurrentPromptId">The prompt about to run: never part of its own context.</param>
/// <param name="CatchUpAfter">
/// The resumed session's <c>last_turn_at</c>: turns answered after it (on other machines) are rendered as a catch-up.
/// Null when no session is resumed.
/// </param>
/// <param name="IncludeContext">
/// False for a session about to be resumed: only the catch-up and <c>SummaryDue</c> are computed, not the full context.
/// </param>
public sealed record BuildConversationContextRequest(
    Guid UserId, Guid ConversationId, Guid CurrentPromptId, DateTimeOffset? CatchUpAfter = null, bool IncludeContext = true);
