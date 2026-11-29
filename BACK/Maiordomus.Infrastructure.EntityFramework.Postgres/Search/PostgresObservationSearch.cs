using System.Globalization;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Memory;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Search;

/// <summary>
/// Postgres search over the generated, weighted <c>search_vector</c> (GIN), with an ILIKE fallback on
/// the trigram index for terms too short for full text. Terms of 3+ characters are prefix-matched and
/// OR-ed, so a partial word still finds its memory and more matching words rank higher. Score:
/// <c>(ts_rank_cd + 0.1 per short term found) × (1 + 0.1·pinned + 0.06·recency + 0.04·stability)</c>,
/// the same boosts as <see cref="ObservationRanking"/>.
/// </summary>
public sealed class PostgresObservationSearch(MaiordomusDbContext db) : IObservationSearch
{
    public async Task<IReadOnlyList<ObservationSearchHit>> SearchAsync(CancellationToken ct, ObservationSearchQuery query)
    {
        var longTerms = query.Terms.Where(t => t.Length >= SearchTerms.MinFullTextLength).ToList();
        var shortTerms = query.Terms.Where(t => t.Length < SearchTerms.MinFullTextLength).ToArray();
        if (longTerms.Count == 0 && shortTerms.Length == 0)
        {
            return [];
        }

        var rows = await db.Database
            .SqlQueryRaw<SearchRow>(BuildSql(longTerms.Count > 0, shortTerms.Length > 0, query.Type is not null), Parameters(query, longTerms, shortTerms))
            .ToListAsync(ct);
        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(r => r.Id).ToList();
        var observations = await db.Set<Observation>()
            .Where(o => ids.Contains(o.Id) && o.UserId == query.UserId)
            .ToDictionaryAsync(o => o.Id, ct);

        return rows
            .Where(r => observations.ContainsKey(r.Id))
            .Select(r => new ObservationSearchHit(observations[r.Id], r.Rank))
            .ToList();
    }

    // Terms hold only letters and digits (SearchTerms.Parse), so the tsquery text built from them carries
    // no operators of its own; it still travels as a parameter, never inside the SQL string.
    private static string BuildSql(bool fullText, bool shortText, bool byType)
    {
        const string tsQuery = "to_tsquery('simple'::regconfig, maiordomus.immutable_unaccent(@tsquery))";
        const string trigramText = "maiordomus.immutable_unaccent(o.title || ' ' || o.content)";
        var shortMatch = $"(SELECT count(*) FROM unnest(@short) AS s(term) WHERE {trigramText} ILIKE '%' || maiordomus.immutable_unaccent(s.term) || '%')";

        var score = string.Join(" + ", new[]
        {
            fullText ? $"ts_rank_cd(o.search_vector, {tsQuery})" : null,
            shortText ? $"{ObservationRanking.ShortTermWeight.ToString(CultureInfo.InvariantCulture)} * {shortMatch}" : null
        }.Where(s => s is not null));
        var match = string.Join(" OR ", new[]
        {
            fullText ? $"o.search_vector @@ {tsQuery}" : null,
            shortText ? $"{shortMatch} > 0" : null
        }.Where(s => s is not null));

        return $"""
            SELECT o.id AS "Id",
                   (({score})
                    * (1
                       + {Invariant(ObservationRanking.PinnedWeight)} * (CASE WHEN o.pinned THEN 1 ELSE 0 END)
                       + {Invariant(ObservationRanking.RecencyWeight)} * (1.0 / (1.0 + greatest(0, extract(epoch FROM (@now - o.updated_at))) / 86400.0 / {Invariant(ObservationRanking.RecencyHalfLifeDays)}))
                       + {Invariant(ObservationRanking.StabilityWeight)} * (least(greatest(o.revision_count - 1 + o.duplicate_count - 1, 0), {ObservationRanking.StabilitySaturation}) / {ObservationRanking.StabilitySaturation}.0)
                      ))::double precision AS "Rank"
            FROM maiordomus.observations o
            WHERE o.user_id = @user
              AND o.deleted_at IS NULL
              {(byType ? "AND o.type = @type" : string.Empty)}
              AND ({match})
            ORDER BY "Rank" DESC, o.updated_at DESC
            LIMIT @limit
            """;
    }

    private static object[] Parameters(ObservationSearchQuery query, IReadOnlyList<string> longTerms, string[] shortTerms)
    {
        var parameters = new List<NpgsqlParameter>
        {
            new("user", NpgsqlDbType.Uuid) { Value = query.UserId },
            new("now", NpgsqlDbType.TimestampTz) { Value = query.Now.UtcDateTime },
            new("limit", NpgsqlDbType.Integer) { Value = query.Limit },
            new("tsquery", NpgsqlDbType.Text) { Value = string.Join(" | ", longTerms.Select(t => t + ":*")) },
            new("short", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = shortTerms }
        };
        if (query.Type is not null)
        {
            parameters.Add(new NpgsqlParameter("type", NpgsqlDbType.Text) { Value = query.Type });
        }

        return [.. parameters];
    }

    private static string Invariant(double value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Raw-SQL result shape; EF maps the quoted column aliases to these properties.</summary>
    internal sealed class SearchRow
    {
        public Guid Id { get; set; }
        public double Rank { get; set; }
    }
}
