namespace Maiordomus.Application.Features.Conversations.GetConversationHistory;

/// <param name="UserId">The token's owner; the only user whose messages are read.</param>
/// <param name="Before">Opaque cursor from a previous page (<c>next</c>), or null for the newest messages.</param>
/// <param name="Limit">1-50, default 20.</param>
/// <param name="IncludeEarlier">Also messages from before the last <c>/new</c> (still the user's own conversation).</param>
public sealed record GetConversationHistoryRequest(Guid UserId, string? Before = null, int? Limit = null, bool IncludeEarlier = false);
