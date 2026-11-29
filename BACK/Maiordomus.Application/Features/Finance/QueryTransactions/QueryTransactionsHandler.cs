using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Finance.QueryTransactions;

public sealed class QueryTransactionsHandler(IMaiordomusDb db) : IQueryTransactionsHandler
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 500;

    public async Task<QueryTransactionsResponse> ExecuteAsync(CancellationToken ct, QueryTransactionsRequest request)
    {
        if (request.From > request.To)
        {
            throw new BusinessException(ErrorCodes.FinanceDateRangeInvalid);
        }

        var category = FinanceRules.OptionalCategory(request.Category);
        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);

        var matches = db.Set<FinanceTransaction>().Where(t => t.UserId == request.UserId);
        if (request.From is { } from)
        {
            matches = matches.Where(t => t.OccurredOn >= from);
        }

        if (request.To is { } to)
        {
            matches = matches.Where(t => t.OccurredOn <= to);
        }

        if (request.AccountId is { } accountId)
        {
            matches = matches.Where(t => t.AccountId == accountId);
        }

        if (category is not null)
        {
            matches = matches.Where(t => t.Category == category);
        }

        // One extra row tells whether the list was cut without a separate count query.
        var rows = await matches
            .OrderByDescending(t => t.OccurredOn)
            .ThenByDescending(t => t.CreatedAt)
            .ThenByDescending(t => t.Id)
            .Take(limit + 1)
            .ToListAsync(ct);

        var accountNames = await db.Set<FinanceAccount>()
            .Where(a => a.UserId == request.UserId)
            .ToDictionaryAsync(a => a.Id, a => a.Name, ct);

        var items = rows
            .Take(limit)
            .Select(t => new TransactionItem(
                t.Id, t.AccountId, accountNames.GetValueOrDefault(t.AccountId, string.Empty), t.AmountMinor,
                t.Currency, t.Category, t.Description, t.OccurredOn))
            .ToList();

        var totals = (await matches
                .GroupBy(t => t.Currency)
                .Select(g => new
                {
                    Currency = g.Key,
                    Income = g.Sum(t => t.AmountMinor > 0 ? t.AmountMinor : 0),
                    Expense = g.Sum(t => t.AmountMinor < 0 ? -t.AmountMinor : 0),
                    Net = g.Sum(t => t.AmountMinor),
                    Count = g.Count()
                })
                .ToListAsync(ct))
            .OrderBy(t => t.Currency, StringComparer.Ordinal)
            .Select(t => new CurrencyTotal(t.Currency, t.Income, t.Expense, t.Net, t.Count))
            .ToList();

        var byCategory = (await matches
                .GroupBy(t => new { t.Category, t.Currency })
                .Select(g => new { g.Key.Category, g.Key.Currency, Net = g.Sum(t => t.AmountMinor), Count = g.Count() })
                .ToListAsync(ct))
            .OrderBy(c => c.Category, StringComparer.Ordinal)
            .ThenBy(c => c.Currency, StringComparer.Ordinal)
            .Select(c => new CategoryTotal(c.Category, c.Currency, c.Net, c.Count))
            .ToList();

        return new QueryTransactionsResponse(items, totals, byCategory, rows.Count > limit);
    }
}
