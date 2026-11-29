using System.Globalization;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Finance.BudgetStatus;

public sealed class BudgetStatusHandler(IMaiordomusDb db, TimeProvider time) : IBudgetStatusHandler
{
    public async Task<BudgetStatusResponse> ExecuteAsync(CancellationToken ct, BudgetStatusRequest request)
    {
        var first = FirstDayOf(request.Month);
        var last = first.AddMonths(1).AddDays(-1);
        var category = FinanceRules.OptionalCategory(request.Category);

        var budgets = db.Set<FinanceBudget>().Where(b => b.UserId == request.UserId);
        if (category is not null)
        {
            budgets = budgets.Where(b => b.Category == category);
        }

        var budgetRows = await budgets.ToListAsync(ct);

        var spending = await db.Set<FinanceTransaction>()
            .Where(t => t.UserId == request.UserId && t.AmountMinor < 0 && t.OccurredOn >= first && t.OccurredOn <= last)
            .GroupBy(t => new { t.Category, t.Currency })
            .Select(g => new { g.Key.Category, g.Key.Currency, Spent = -g.Sum(t => t.AmountMinor) })
            .ToListAsync(ct);
        var spent = spending.ToDictionary(s => (s.Category, s.Currency), s => s.Spent);

        var items = budgetRows
            .OrderBy(b => b.Category, StringComparer.Ordinal)
            .ThenBy(b => b.Currency, StringComparer.Ordinal)
            .Select(b =>
            {
                var spentMinor = spent.GetValueOrDefault((b.Category, b.Currency));
                return new BudgetStatusItem(
                    b.Category, b.Currency, b.LimitMinor, spentMinor, b.LimitMinor - spentMinor,
                    Math.Round(spentMinor * 100.0 / b.LimitMinor, 1, MidpointRounding.AwayFromZero));
            })
            .ToList();

        return new BudgetStatusResponse(first.ToString("yyyy-MM", CultureInfo.InvariantCulture), items);
    }

    private DateOnly FirstDayOf(string? month)
    {
        if (month is null)
        {
            var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            return new DateOnly(today.Year, today.Month, 1);
        }

        return DateOnly.TryParseExact(month.Trim(), "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first)
            ? first
            : throw new BusinessException(ErrorCodes.FinanceMonthInvalid);
    }
}
