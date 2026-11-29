using Maiordomus.Application.Features.Finance.AddTransaction;
using Maiordomus.Application.Features.Finance.BudgetStatus;
using Maiordomus.Application.Features.Finance.ListAccounts;
using Maiordomus.Application.Features.Finance.QueryTransactions;
using Maiordomus.Application.Features.Finance.SetBudget;
using Maiordomus.Application.Features.Finance.UpsertAccount;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Finance;

/// <summary>Runs every finance handler over one in-memory database, so tests read like the tool calls.</summary>
public abstract class FinanceFixture
{
    protected static readonly Guid UserA = Guid.NewGuid();
    protected static readonly Guid UserB = Guid.NewGuid();

    protected readonly TestDb Db = new();
    protected readonly TestClock Clock = new();

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected Task<UpsertAccountResponse> UpsertAccount(Guid user, string? name, string? type = "checking", string? currency = "EUR", Guid? id = null) =>
        new UpsertAccountHandler(Db.New(), Clock).ExecuteAsync(Ct, new UpsertAccountRequest(user, id, name, type, currency));

    protected Task<ListAccountsResponse> ListAccounts(Guid user) =>
        new ListAccountsHandler(Db.New()).ExecuteAsync(Ct, new ListAccountsRequest(user));

    protected Task<AddTransactionResponse> AddTransaction(
        Guid user, Guid accountId, long amountMinor, string? currency = "EUR", string? category = "groceries",
        string? description = null, DateOnly? occurredOn = null) =>
        new AddTransactionHandler(Db.New(), Clock).ExecuteAsync(Ct,
            new AddTransactionRequest(user, accountId, amountMinor, currency, category, description, occurredOn));

    protected Task<QueryTransactionsResponse> Query(
        Guid user, DateOnly? from = null, DateOnly? to = null, Guid? accountId = null, string? category = null, int? limit = null) =>
        new QueryTransactionsHandler(Db.New()).ExecuteAsync(Ct,
            new QueryTransactionsRequest(user, from, to, accountId, category, limit));

    protected Task<SetBudgetResponse> SetBudget(Guid user, string? category, long limitMinor, string? currency = "EUR") =>
        new SetBudgetHandler(Db.New(), Clock).ExecuteAsync(Ct, new SetBudgetRequest(user, category, currency, limitMinor));

    protected Task<BudgetStatusResponse> BudgetStatus(Guid user, string? month, string? category = null) =>
        new BudgetStatusHandler(Db.New(), Clock).ExecuteAsync(Ct, new BudgetStatusRequest(user, month, category));

    protected static DateOnly Day(int year, int month, int day) => new(year, month, day);
}
