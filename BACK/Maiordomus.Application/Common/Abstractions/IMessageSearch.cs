namespace Maiordomus.Application.Common.Abstractions;

/// <summary>
/// Full-text search over the messages of one conversation of one user, for <c>conversation_search</c>. Postgres answers it
/// with the unaccented 'simple' tsvector of migration 0.0.14 (and an unaccented ILIKE for short terms); tests and the
/// Development in-memory database with plain accent- and case-insensitive contains matching. Replies written by tainted
/// runs are never matched, so their text cannot leak through which query finds them.
/// </summary>
public interface IMessageSearch
{
    /// <summary>Ids of the matching messages, best first, at most <see cref="MessageSearchQuery.Limit"/>.</summary>
    Task<IReadOnlyList<Guid>> SearchAsync(CancellationToken ct, MessageSearchQuery query);
}

/// <param name="UserId">The owner; implementations never return another user's rows.</param>
/// <param name="Terms">Lowercased, distinct, letters-and-digits-only terms (<c>SearchTerms.Parse</c>).</param>
/// <param name="After">Only messages created after this instant (the last reset), or null for all.</param>
/// <param name="Limit">Maximum hits, already clamped.</param>
public sealed record MessageSearchQuery(Guid UserId, Guid ConversationId, IReadOnlyList<string> Terms, DateTimeOffset? After, int Limit);
