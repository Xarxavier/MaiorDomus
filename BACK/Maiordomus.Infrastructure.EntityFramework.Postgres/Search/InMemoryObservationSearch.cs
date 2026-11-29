using System.Globalization;
using System.Text;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Memory;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Search;

/// <summary>
/// Search for tests and the Development in-memory database: case- and accent-insensitive contains
/// matching, scored with the same field weights and boosts as the Postgres search. It loads the
/// user's rows into memory, which is fine for a development data set and nothing else.
/// </summary>
public sealed class InMemoryObservationSearch(IMaiordomusDb db) : IObservationSearch
{
    public async Task<IReadOnlyList<ObservationSearchHit>> SearchAsync(CancellationToken ct, ObservationSearchQuery query)
    {
        var rows = await db.Set<Observation>()
            .Where(o => o.UserId == query.UserId && o.DeletedAt == null && (query.Type == null || o.Type == query.Type))
            .ToListAsync(ct);
        var terms = query.Terms.Select(Fold).ToList();

        return rows
            .Select(o => new ObservationSearchHit(o, TextScore(o, terms) * ObservationRanking.Boost(o, query.Now)))
            .Where(h => h.Rank > 0)
            .OrderByDescending(h => h.Rank)
            .ThenByDescending(h => h.Observation.UpdatedAt)
            .Take(query.Limit)
            .ToList();
    }

    private static double TextScore(Observation o, IReadOnlyList<string> terms)
    {
        var title = Fold(o.Title);
        var topicKey = Fold(o.TopicKey ?? string.Empty);
        var content = Fold(o.Content);
        var score = 0.0;
        foreach (var term in terms)
        {
            if (term.Length < SearchTerms.MinFullTextLength)
            {
                // Mirrors the trigram fallback, which looks at title and content only.
                score += title.Contains(term) || content.Contains(term) ? ObservationRanking.ShortTermWeight : 0;
                continue;
            }

            score += (title.Contains(term) ? ObservationRanking.TitleWeight : 0)
                + (topicKey.Contains(term) ? ObservationRanking.TopicKeyWeight : 0)
                + (content.Contains(term) ? ObservationRanking.ContentWeight : 0);
        }

        return score;
    }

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
