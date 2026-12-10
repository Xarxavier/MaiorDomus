namespace Maiordomus.Application.Features.Conversations.GetConversationHistory;

/// <param name="Items">Newest first.</param>
/// <param name="Next">Cursor for the next (older) page, or null when there is none.</param>
public sealed record GetConversationHistoryResponse(IReadOnlyList<ConversationHistoryItem> Items, string? Next);

/// <param name="Role"><c>user</c> or <c>assistant</c>.</param>
/// <param name="Text">The message, cut to <see cref="GetConversationHistoryHandler.MaxTextLength"/>; null when withheld.</param>
/// <param name="Cut">The text was longer and is cut.</param>
/// <param name="Withheld"><c>email</c> for a reply written after reading email: its text is never returned.</param>
/// <param name="Answered">False for a user message whose prompt failed; null for replies.</param>
public sealed record ConversationHistoryItem(Guid Id, string Role, DateTimeOffset At, string? Text, bool Cut, string? Withheld, bool? Answered);
