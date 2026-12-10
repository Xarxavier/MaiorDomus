namespace Maiordomus.Application.Features.Conversations.SearchConversation;

/// <param name="Items">Best match first.</param>
public sealed record SearchConversationResponse(IReadOnlyList<ConversationSearchItem> Items);

/// <param name="Role"><c>user</c> or <c>assistant</c>.</param>
/// <param name="Preview">The first <see cref="SearchConversationHandler.PreviewLength"/> characters of the message.</param>
public sealed record ConversationSearchItem(Guid Id, string Role, DateTimeOffset At, string Preview);
