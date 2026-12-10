using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Memory;
using Maiordomus.Shared;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Search;

/// <summary>
/// Postgres search over one conversation's messages (migration 0.0.14): terms of 3+ characters are prefix-matched and OR-ed
/// against the unaccented 'simple' tsvector (same expression as its index), shorter ones are an unaccented ILIKE, which no
/// index serves; the conversation filter bounds the rows either way. Score: <c>ts_rank_cd + 0.1 per short term found</c>, then the
/// newest first. Replies written by tainted runs are excluded in the query itself. The query runs in its own transaction with
/// a <see cref="StatementTimeoutMilliseconds"/> limit, and any database failure (that limit included) becomes
/// <c>msnConversationSearchUnavailable</c> instead of a server error.
/// </summary>
public sealed class PostgresMessageSearch(MaiordomusDbContext db) : IMessageSearch
{
    /// <summary>Longest a search may run in the database (<c>SET LOCAL statement_timeout</c>).</summary>
    public const int StatementTimeoutMilliseconds = 2000;

    public async Task<IReadOnlyList<Guid>> SearchAsync(CancellationToken ct, MessageSearchQuery query)
    {
        var longTerms = query.Terms.Where(t => t.Length >= SearchTerms.MinFullTextLength).ToList();
        var shortTerms = query.Terms.Where(t => t.Length < SearchTerms.MinFullTextLength).ToArray();
        if (longTerms.Count == 0 && shortTerms.Length == 0)
        {
            return [];
        }

        try
        {
            // SET LOCAL lasts until the end of this transaction only, so the pooled connection keeps its default.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync($"SET LOCAL statement_timeout = {StatementTimeoutMilliseconds}", ct);
            var rows = await db.Database
                .SqlQueryRaw<SearchRow>(BuildSql(longTerms.Count > 0, shortTerms.Length > 0, query.After is not null), Parameters(query, longTerms, shortTerms))
                .ToListAsync(ct);
            await transaction.CommitAsync(ct);
            return [.. rows.Select(r => r.Id)];
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException && !ct.IsCancellationRequested)
        {
            // Never the query text nor the database's message: only that the search is unavailable now.
            throw new BusinessException(ErrorCodes.ConversationSearchUnavailable);
        }
    }

    // Terms hold only letters and digits (SearchTerms.Parse), so the tsquery text built from them carries no operators of its
    // own; it still travels as a parameter, never inside the SQL string.
    private static string BuildSql(bool fullText, bool shortText, bool after)
    {
        const string vector = "to_tsvector('simple'::regconfig, maiordomus.immutable_unaccent(m.text))";
        const string tsQuery = "to_tsquery('simple'::regconfig, maiordomus.immutable_unaccent(@tsquery))";
        var shortMatch = "(SELECT count(*) FROM unnest(@short) AS s(term) WHERE maiordomus.immutable_unaccent(m.text) ILIKE '%' || maiordomus.immutable_unaccent(s.term) || '%')";

        var score = string.Join(" + ", new[]
        {
            fullText ? $"ts_rank_cd({vector}, {tsQuery})" : null,
            shortText ? $"0.1 * {shortMatch}" : null,
        }.Where(s => s is not null));
        var match = string.Join(" OR ", new[]
        {
            fullText ? $"{vector} @@ {tsQuery}" : null,
            shortText ? $"{shortMatch} > 0" : null,
        }.Where(s => s is not null));

        return $"""
            SELECT m.id AS "Id", ({score})::double precision AS "Rank"
            FROM maiordomus.messages m
            WHERE m.user_id = @user
              AND m.conversation_id = @conversation
              AND NOT m.tainted
              AND NOT starts_with(m.text, @warning)
              AND (m.direction = 'outbound' OR m.status IN ('answered', 'failed'))
              {(after ? "AND m.created_at > @after" : string.Empty)}
              AND ({match})
            ORDER BY "Rank" DESC, m.created_at DESC, m.id DESC
            LIMIT @limit
            """;
    }

    private static object[] Parameters(MessageSearchQuery query, IReadOnlyList<string> longTerms, string[] shortTerms)
    {
        var parameters = new List<NpgsqlParameter>
        {
            new("user", NpgsqlDbType.Uuid) { Value = query.UserId },
            new("conversation", NpgsqlDbType.Uuid) { Value = query.ConversationId },
            new("limit", NpgsqlDbType.Integer) { Value = query.Limit },
            new("tsquery", NpgsqlDbType.Text) { Value = string.Join(" | ", longTerms.Select(t => t + ":*")) },
            new("short", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = shortTerms },
            // Replies an older server stored without the taint flag still carry the agent's mail warning.
            new("warning", NpgsqlDbType.Text) { Value = TaintedReplyWarning.Prefix },
        };
        if (query.After is { } after)
        {
            parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.TimestampTz) { Value = after.UtcDateTime });
        }

        return [.. parameters];
    }

    /// <summary>Raw-SQL result shape; EF maps the quoted column aliases to these properties.</summary>
    internal sealed class SearchRow
    {
        public Guid Id { get; set; }
        public double Rank { get; set; }
    }
}
