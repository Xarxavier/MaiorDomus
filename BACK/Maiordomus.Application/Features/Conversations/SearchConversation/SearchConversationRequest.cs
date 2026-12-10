namespace Maiordomus.Application.Features.Conversations.SearchConversation;

/// <param name="UserId">The token's owner; the only user whose messages are searched.</param>
/// <param name="Query">Keywords; accents and case are ignored.</param>
/// <param name="Limit">1-20, default 10.</param>
/// <param name="IncludeEarlier">Also messages from before the last <c>/new</c>.</param>
public sealed record SearchConversationRequest(Guid UserId, string Query, int? Limit = null, bool IncludeEarlier = false);
