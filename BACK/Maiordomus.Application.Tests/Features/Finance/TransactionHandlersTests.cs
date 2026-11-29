using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Finance.QueryTransactions;

namespace Maiordomus.Application.Tests.Features.Finance;

public class TransactionHandlersTests : FinanceFixture
{
    [Fact]
    public async Task Adds_a_transaction_with_a_normalized_category()
    {
        var account = await UpsertAccount(UserA, "Main");

        var result = await AddTransaction(UserA, account.Id, -1_250, " eur ", "  Groceries ", "  market ", Day(2026, 1, 14));

        Assert.Equal(account.Id, result.AccountId);
        Assert.Equal("Main", result.AccountName);
        Assert.Equal(-1_250, result.AmountMinor);
        Assert.Equal("EUR", result.Currency);
        Assert.Equal("groceries", result.Category);
        Assert.Equal("market", result.Description);
        Assert.Equal(Day(2026, 1, 14), result.OccurredOn);
        var stored = Assert.Single(await Db.AllAsync<FinanceTransaction>());
        Assert.Equal(result.Id, stored.Id);
        Assert.Equal(UserA, stored.UserId);
        Assert.Equal(account.Id, stored.AccountId);
        Assert.Equal(-1_250, stored.AmountMinor);
        Assert.Equal("EUR", stored.Currency);
        Assert.Equal("groceries", stored.Category);
        Assert.Equal("market", stored.Description);
        Assert.Equal(Day(2026, 1, 14), stored.OccurredOn);
        Assert.Equal(Clock.GetUtcNow(), stored.CreatedAt);
    }

    [Fact]
    public async Task The_date_defaults_to_today_in_utc_and_an_empty_description_to_none()
    {
        var account = await UpsertAccount(UserA, "Main");

        var result = await AddTransaction(UserA, account.Id, 500, description: "   ");

        Assert.Equal(DateOnly.FromDateTime(Clock.GetUtcNow().UtcDateTime), result.OccurredOn);
        Assert.Null(Assert.Single(await Db.AllAsync<FinanceTransaction>()).Description);
    }

    [Fact]
    public async Task A_currency_other_than_the_accounts_is_refused()
    {
        var account = await UpsertAccount(UserA, "Main", currency: "EUR");

        var error = await Assert.ThrowsAsync<BusinessException>(() => AddTransaction(UserA, account.Id, -100, "USD"));

        Assert.Equal(ErrorCodes.CurrencyMismatch, error.Code);
        Assert.Empty(await Db.AllAsync<FinanceTransaction>());
    }

    [Fact]
    public async Task Another_users_account_is_not_found()
    {
        var theirs = await UpsertAccount(UserB, "Theirs");

        var error = await Assert.ThrowsAsync<NotFoundException>(() => AddTransaction(UserA, theirs.Id, -100));

        Assert.Equal(ErrorCodes.FinanceAccountNotFound, error.Code);
        Assert.Empty(await Db.AllAsync<FinanceTransaction>());
    }

    public static TheoryData<long, string?, string?, string?, string> BadTransactions => new()
    {
        { 0, "EUR", "groceries", null, ErrorCodes.FinanceAmountInvalid },
        { -100, null, "groceries", null, ErrorCodes.CurrencyInvalid },
        { -100, "EURO", "groceries", null, ErrorCodes.CurrencyInvalid },
        { -100, "EUR", null, null, ErrorCodes.FinanceCategoryRequired },
        { -100, "EUR", "   ", null, ErrorCodes.FinanceCategoryRequired },
        { -100, "EUR", new string('c', 51), null, ErrorCodes.FinanceCategoryTooLong },
        { -100, "EUR", "groceries", new string('d', 501), ErrorCodes.FinanceDescriptionTooLong }
    };

    [Theory]
    [MemberData(nameof(BadTransactions))]
    public async Task Refuses_an_invalid_transaction(long amount, string? currency, string? category, string? description, string code)
    {
        var account = await UpsertAccount(UserA, "Main");

        var error = await Assert.ThrowsAsync<BusinessException>(() => AddTransaction(UserA, account.Id, amount, currency, category, description));

        Assert.Equal(code, error.Code);
        Assert.Empty(await Db.AllAsync<FinanceTransaction>());
    }

    [Fact]
    public async Task Query_filters_by_inclusive_date_range_account_and_category_newest_first()
    {
        var bank = await UpsertAccount(UserA, "Bank");
        var wallet = await UpsertAccount(UserA, "Wallet", "cash");
        var before = await AddTransaction(UserA, bank.Id, -100, occurredOn: Day(2026, 1, 9));
        var first = await AddTransaction(UserA, bank.Id, -200, occurredOn: Day(2026, 1, 10));
        var last = await AddTransaction(UserA, bank.Id, -300, occurredOn: Day(2026, 1, 20));
        await AddTransaction(UserA, bank.Id, -400, occurredOn: Day(2026, 1, 21));
        var otherAccount = await AddTransaction(UserA, wallet.Id, -500, occurredOn: Day(2026, 1, 16));
        var otherCategory = await AddTransaction(UserA, bank.Id, -600, category: "rent", occurredOn: Day(2026, 1, 15));

        var range = await Query(UserA, Day(2026, 1, 10), Day(2026, 1, 20));
        Assert.Equal([last.Id, otherAccount.Id, otherCategory.Id, first.Id], range.Items.Select(i => i.Id));
        Assert.DoesNotContain(range.Items, i => i.Id == before.Id);

        var byAccount = await Query(UserA, accountId: wallet.Id);
        Assert.Equal([otherAccount.Id], byAccount.Items.Select(i => i.Id));
        Assert.Equal("Wallet", byAccount.Items[0].AccountName);

        var byCategory = await Query(UserA, category: " RENT ");
        Assert.Equal([otherCategory.Id], byCategory.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task Query_totals_per_currency_and_per_category()
    {
        var eur = await UpsertAccount(UserA, "Euro account", currency: "EUR");
        var usd = await UpsertAccount(UserA, "Dollar account", currency: "USD");
        await AddTransaction(UserA, eur.Id, 300_000, category: "salary");
        await AddTransaction(UserA, eur.Id, -1_250, category: "groceries");
        await AddTransaction(UserA, eur.Id, -750, category: "groceries");
        await AddTransaction(UserA, eur.Id, 200, category: "groceries");
        await AddTransaction(UserA, usd.Id, -4_000, "USD", "groceries");
        await AddTransaction(UserB, (await UpsertAccount(UserB, "Theirs")).Id, -999_999);

        var result = await Query(UserA);

        Assert.Equal(5, result.Items.Count);
        Assert.False(result.Truncated);
        Assert.Equal(
            [new CurrencyTotal("EUR", 300_200, 2_000, 298_200, 4), new CurrencyTotal("USD", 0, 4_000, -4_000, 1)],
            result.Totals);
        Assert.Equal(
            [
                new CategoryTotal("groceries", "EUR", -1_800, 3),
                new CategoryTotal("groceries", "USD", -4_000, 1),
                new CategoryTotal("salary", "EUR", 300_000, 1)
            ],
            result.ByCategory);
    }

    [Fact]
    public async Task Query_caps_items_but_totals_cover_every_match()
    {
        var account = await UpsertAccount(UserA, "Main");
        for (var i = 0; i < 5; i++)
        {
            await AddTransaction(UserA, account.Id, -100, occurredOn: Day(2026, 1, 1 + i));
        }

        var result = await Query(UserA, limit: 2);

        Assert.Equal(2, result.Items.Count);
        Assert.Equal(Day(2026, 1, 5), result.Items[0].OccurredOn);
        Assert.True(result.Truncated);
        Assert.Equal(-500, Assert.Single(result.Totals).NetMinor);
    }

    [Fact]
    public async Task Query_refuses_a_reversed_date_range()
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => Query(UserA, Day(2026, 2, 1), Day(2026, 1, 1)));

        Assert.Equal(ErrorCodes.FinanceDateRangeInvalid, error.Code);
    }
}
