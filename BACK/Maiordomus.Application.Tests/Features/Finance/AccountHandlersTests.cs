using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;

namespace Maiordomus.Application.Tests.Features.Finance;

public class AccountHandlersTests : FinanceFixture
{
    [Fact]
    public async Task Creates_an_account_normalizing_type_and_currency()
    {
        var result = await UpsertAccount(UserA, "  Main bank ", " Checking ", " eur ");

        Assert.True(result.Created);
        Assert.Equal("Main bank", result.Name);
        Assert.Equal("checking", result.Type);
        Assert.Equal("EUR", result.Currency);
        var stored = Assert.Single(await Db.AllAsync<FinanceAccount>());
        Assert.Equal(result.Id, stored.Id);
        Assert.Equal(UserA, stored.UserId);
        Assert.Equal("Main bank", stored.Name);
        Assert.Equal("checking", stored.Type);
        Assert.Equal("EUR", stored.Currency);
        Assert.Equal(Clock.GetUtcNow(), stored.CreatedAt);
    }

    [Fact]
    public async Task Upserting_the_same_name_in_another_case_updates_the_existing_account()
    {
        var created = await UpsertAccount(UserA, "Main", "checking", "EUR");
        Clock.Advance(TimeSpan.FromMinutes(1));

        var updated = await UpsertAccount(UserA, "MAIN", "savings", "EUR");

        Assert.False(updated.Created);
        Assert.Equal(created.Id, updated.Id);
        var stored = Assert.Single(await Db.AllAsync<FinanceAccount>());
        Assert.Equal("MAIN", stored.Name);
        Assert.Equal("savings", stored.Type);
        Assert.Equal(Clock.GetUtcNow(), stored.UpdatedAt);
    }

    [Fact]
    public async Task The_same_name_is_free_for_another_user()
    {
        await UpsertAccount(UserA, "Main");

        var theirs = await UpsertAccount(UserB, "Main");

        Assert.True(theirs.Created);
        Assert.Equal(2, (await Db.AllAsync<FinanceAccount>()).Count);
    }

    [Fact]
    public async Task Renaming_by_id_onto_another_accounts_name_is_refused()
    {
        await UpsertAccount(UserA, "Main");
        var cash = await UpsertAccount(UserA, "Wallet", "cash");

        var error = await Assert.ThrowsAsync<BusinessException>(() => UpsertAccount(UserA, "main", "cash", "EUR", cash.Id));

        Assert.Equal(ErrorCodes.FinanceAccountNameTaken, error.Code);
        Assert.Contains(await Db.AllAsync<FinanceAccount>(), a => a.Id == cash.Id && a.Name == "Wallet");
    }

    [Fact]
    public async Task Renames_by_id()
    {
        var cash = await UpsertAccount(UserA, "Wallet", "cash");

        var renamed = await UpsertAccount(UserA, "Pocket", "cash", "EUR", cash.Id);

        Assert.False(renamed.Created);
        Assert.Equal("Pocket", Assert.Single(await Db.AllAsync<FinanceAccount>()).Name);
    }

    [Fact]
    public async Task Another_users_account_id_is_not_found()
    {
        var theirs = await UpsertAccount(UserB, "Main");

        var error = await Assert.ThrowsAsync<NotFoundException>(() => UpsertAccount(UserA, "Hijack", "cash", "EUR", theirs.Id));

        Assert.Equal(ErrorCodes.FinanceAccountNotFound, error.Code);
        Assert.Equal("Main", Assert.Single(await Db.AllAsync<FinanceAccount>()).Name);
    }

    [Fact]
    public async Task The_currency_cannot_change_once_the_account_has_transactions()
    {
        var account = await UpsertAccount(UserA, "Main", "checking", "EUR");
        await AddTransaction(UserA, account.Id, -100);

        var error = await Assert.ThrowsAsync<BusinessException>(() => UpsertAccount(UserA, "Main", "checking", "USD"));

        Assert.Equal(ErrorCodes.FinanceAccountCurrencyLocked, error.Code);
        Assert.Equal("EUR", Assert.Single(await Db.AllAsync<FinanceAccount>()).Currency);
    }

    [Fact]
    public async Task The_currency_can_change_while_the_account_is_empty()
    {
        await UpsertAccount(UserA, "Main", "checking", "EUR");

        var updated = await UpsertAccount(UserA, "Main", "checking", "USD");

        Assert.Equal("USD", updated.Currency);
    }

    [Theory]
    [InlineData(null, "checking", "EUR", ErrorCodes.FinanceAccountNameRequired)]
    [InlineData("  ", "checking", "EUR", ErrorCodes.FinanceAccountNameRequired)]
    [InlineData("Main", "piggybank", "EUR", ErrorCodes.FinanceAccountTypeInvalid)]
    [InlineData("Main", null, "EUR", ErrorCodes.FinanceAccountTypeInvalid)]
    [InlineData("Main", "checking", "EURO", ErrorCodes.CurrencyInvalid)]
    [InlineData("Main", "checking", "E1R", ErrorCodes.CurrencyInvalid)]
    [InlineData("Main", "checking", null, ErrorCodes.CurrencyInvalid)]
    public async Task Refuses_an_invalid_account(string? name, string? type, string? currency, string code)
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => UpsertAccount(UserA, name, type, currency));

        Assert.Equal(code, error.Code);
        Assert.Empty(await Db.AllAsync<FinanceAccount>());
    }

    [Fact]
    public async Task Refuses_a_too_long_name()
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => UpsertAccount(UserA, new string('n', 101)));

        Assert.Equal(ErrorCodes.FinanceAccountNameTooLong, error.Code);
    }

    [Theory]
    [InlineData("checking")]
    [InlineData("savings")]
    [InlineData("cash")]
    [InlineData("credit")]
    [InlineData("investment")]
    [InlineData("other")]
    public async Task Accepts_every_account_type(string type)
    {
        var result = await UpsertAccount(UserA, "Account", type);

        Assert.Equal(type, result.Type);
    }

    [Fact]
    public async Task Lists_only_the_callers_accounts_by_name_with_balances()
    {
        var wallet = await UpsertAccount(UserA, "wallet", "cash");
        var bank = await UpsertAccount(UserA, "Bank", "checking");
        await UpsertAccount(UserB, "Theirs");
        await AddTransaction(UserA, bank.Id, 200_000, category: "salary");
        await AddTransaction(UserA, bank.Id, -1_250);

        var result = await ListAccounts(UserA);

        Assert.Equal([bank.Id, wallet.Id], result.Items.Select(a => a.Id));
        Assert.Equal(new AccountItemExpectation("Bank", "checking", "EUR", 198_750), AccountItemExpectation.Of(result.Items[0]));
        Assert.Equal(0, result.Items[1].BalanceMinor);
    }

    private sealed record AccountItemExpectation(string Name, string Type, string Currency, long BalanceMinor)
    {
        public static AccountItemExpectation Of(Application.Features.Finance.ListAccounts.AccountItem item) =>
            new(item.Name, item.Type, item.Currency, item.BalanceMinor);
    }
}
