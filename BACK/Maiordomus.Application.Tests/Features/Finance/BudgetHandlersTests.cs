using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Finance.BudgetStatus;

namespace Maiordomus.Application.Tests.Features.Finance;

public class BudgetHandlersTests : FinanceFixture
{
    [Fact]
    public async Task Sets_a_budget_with_a_normalized_category_and_currency()
    {
        var result = await SetBudget(UserA, " Groceries ", 40_000, "eur");

        Assert.True(result.Created);
        Assert.Equal("groceries", result.Category);
        Assert.Equal("EUR", result.Currency);
        Assert.Equal(40_000, result.LimitMinor);
        var stored = Assert.Single(await Db.AllAsync<FinanceBudget>());
        Assert.Equal(result.Id, stored.Id);
        Assert.Equal(UserA, stored.UserId);
        Assert.Equal("groceries", stored.Category);
        Assert.Equal("EUR", stored.Currency);
        Assert.Equal(40_000, stored.LimitMinor);
        Assert.Equal(Clock.GetUtcNow(), stored.CreatedAt);
    }

    [Fact]
    public async Task Setting_it_again_replaces_the_limit_per_category_and_currency()
    {
        var first = await SetBudget(UserA, "groceries", 40_000);
        Clock.Advance(TimeSpan.FromMinutes(1));

        var again = await SetBudget(UserA, "GROCERIES", 50_000);
        await SetBudget(UserA, "groceries", 30_000, "USD");
        await SetBudget(UserB, "groceries", 10_000);

        Assert.False(again.Created);
        Assert.Equal(first.Id, again.Id);
        var budgets = await Db.AllAsync<FinanceBudget>();
        Assert.Equal(3, budgets.Count);
        var replaced = budgets.Single(b => b.Id == first.Id);
        Assert.Equal(50_000, replaced.LimitMinor);
        Assert.Equal(Clock.GetUtcNow(), replaced.UpdatedAt);
    }

    [Theory]
    [InlineData("groceries", 0, "EUR", ErrorCodes.FinanceBudgetLimitInvalid)]
    [InlineData("groceries", -1, "EUR", ErrorCodes.FinanceBudgetLimitInvalid)]
    [InlineData(" ", 100, "EUR", ErrorCodes.FinanceCategoryRequired)]
    [InlineData("groceries", 100, "EU", ErrorCodes.CurrencyInvalid)]
    public async Task Refuses_an_invalid_budget(string category, long limit, string currency, string code)
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => SetBudget(UserA, category, limit, currency));

        Assert.Equal(code, error.Code);
        Assert.Empty(await Db.AllAsync<FinanceBudget>());
    }

    [Fact]
    public async Task Status_counts_only_expenses_of_that_category_currency_and_month()
    {
        var eur = await UpsertAccount(UserA, "Euro account", currency: "EUR");
        var usd = await UpsertAccount(UserA, "Dollar account", currency: "USD");
        await SetBudget(UserA, "groceries", 40_000);
        await AddTransaction(UserA, eur.Id, -10_000, occurredOn: Day(2026, 1, 1));
        await AddTransaction(UserA, eur.Id, -20_000, occurredOn: Day(2026, 1, 31));
        await AddTransaction(UserA, eur.Id, 5_000, occurredOn: Day(2026, 1, 15)); // a refund is not spending
        await AddTransaction(UserA, eur.Id, -7_000, occurredOn: Day(2025, 12, 31));
        await AddTransaction(UserA, eur.Id, -8_000, occurredOn: Day(2026, 2, 1));
        await AddTransaction(UserA, eur.Id, -9_000, category: "rent", occurredOn: Day(2026, 1, 10));
        await AddTransaction(UserA, usd.Id, -6_000, "USD", occurredOn: Day(2026, 1, 10));
        await AddTransaction(UserB, (await UpsertAccount(UserB, "Theirs")).Id, -99_000, occurredOn: Day(2026, 1, 10));

        var result = await BudgetStatus(UserA, "2026-01");

        Assert.Equal("2026-01", result.Month);
        Assert.Equal([new BudgetStatusItem("groceries", "EUR", 40_000, 30_000, 10_000, 75.0)], result.Items);
    }

    [Fact]
    public async Task Status_reports_overspending_as_negative_remaining()
    {
        var account = await UpsertAccount(UserA, "Main");
        await SetBudget(UserA, "leisure", 3_000);
        await AddTransaction(UserA, account.Id, -4_000, category: "leisure", occurredOn: Day(2026, 1, 3));

        var item = Assert.Single((await BudgetStatus(UserA, "2026-01")).Items);

        Assert.Equal(4_000, item.SpentMinor);
        Assert.Equal(-1_000, item.RemainingMinor);
        Assert.Equal(133.3, item.PercentUsed);
    }

    [Fact]
    public async Task Status_defaults_to_the_current_utc_month_and_filters_by_category()
    {
        var account = await UpsertAccount(UserA, "Main");
        await SetBudget(UserA, "groceries", 10_000);
        await SetBudget(UserA, "rent", 90_000);
        await AddTransaction(UserA, account.Id, -2_500, occurredOn: DateOnly.FromDateTime(Clock.GetUtcNow().UtcDateTime));

        var all = await BudgetStatus(UserA, null);
        Assert.Equal("2026-01", all.Month);
        Assert.Equal(["groceries", "rent"], all.Items.Select(i => i.Category));
        Assert.Equal(2_500, all.Items[0].SpentMinor);
        Assert.Equal(0, all.Items[1].SpentMinor);
        Assert.Equal(0.0, all.Items[1].PercentUsed);

        var filtered = await BudgetStatus(UserA, null, " Rent ");
        Assert.Equal(["rent"], filtered.Items.Select(i => i.Category));
    }

    [Theory]
    [InlineData("2026-13")]
    [InlineData("2026-1")]
    [InlineData("January")]
    [InlineData("2026-01-15")]
    public async Task Status_refuses_a_malformed_month(string month)
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => BudgetStatus(UserA, month));

        Assert.Equal(ErrorCodes.FinanceMonthInvalid, error.Code);
    }
}
