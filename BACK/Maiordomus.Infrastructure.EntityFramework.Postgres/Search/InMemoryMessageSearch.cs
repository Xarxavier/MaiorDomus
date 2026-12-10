using System.Globalization;
using System.Text;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Memory;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Search;

/// <summary>
/// Message search for tests and the Development in-memory database: case- and accent-insensitive contains matching, scored
/// like the Postgres search (one point per long term found, a tenth per short one). It loads the conversation's rows into
/// memory, which is fine for a development data set and nothing else.
/// </summary>
public sealed class InMemoryMessageSearch(IMaiordomusDb db) : IMessageSearch
{
    public async Task<IReadOnlyList<Guid>> SearchAsync(CancellationToken ct, MessageSearchQuery query)
    {
        var rows = await db.Set<ConversationMessage>()
            .Where(m => m.UserId == query.UserId && m.ConversationId == query.ConversationId && !m.Tainted
                && (m.Direction == ConversationMessageDirection.Outbound
                    || m.Status == ConversationMessageStatus.Answered
                    || m.Status == ConversationMessageStatus.Failed)
                && (query.After == null || m.CreatedAt > query.After))
            .ToListAsync(ct);
        var terms = query.Terms.Select(Fold).ToList();

        return rows
            .Where(m => !ConversationMessages.IsWithheld(m))
            .Select(m => (Message: m, Score: Score(Fold(m.Text), terms)))
            .Where(h => h.Score > 0)
            .OrderByDescending(h => h.Score)
            .ThenByDescending(h => h.Message.CreatedAt)
            .Take(query.Limit)
            .Select(h => h.Message.Id)
            .ToList();
    }

    private static double Score(string text, IReadOnlyList<string> terms) =>
        terms.Sum(t => text.Contains(t, StringComparison.Ordinal) ? (t.Length < SearchTerms.MinFullTextLength ? 0.1 : 1.0) : 0);

    /// <summary>Lowercase without diacritics, the in-memory stand-in for Postgres' <c>unaccent</c>.</summary>
    private static string Fold(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }
}
