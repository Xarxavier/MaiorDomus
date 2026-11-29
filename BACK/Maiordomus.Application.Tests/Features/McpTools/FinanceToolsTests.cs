using System.Reflection;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Finance.AddTransaction;
using Maiordomus.Application.Features.Finance.BudgetStatus;
using Maiordomus.Application.Features.Finance.ListAccounts;
using Maiordomus.Application.Features.Finance.QueryTransactions;
using Maiordomus.Application.Features.Finance.SetBudget;
using Maiordomus.Application.Features.Finance.UpsertAccount;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Mcp.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Maiordomus.Application.Tests.Features.McpTools;

public class FinanceToolsTests
{
    private static readonly Guid UserA = Guid.NewGuid();
    private static readonly Guid UserB = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FinanceTools Tools(Guid user) => new(
        new UpsertAccountHandler(_db.New(), _clock),
        new ListAccountsHandler(_db.New()),
        new AddTransactionHandler(_db.New(), _clock),
        new QueryTransactionsHandler(_db.New()),
        new SetBudgetHandler(_db.New(), _clock),
        new BudgetStatusHandler(_db.New(), _clock),
        ToolUser.For(user));

    [Fact]
    public async Task Records_and_reports_money_in_minor_units_for_the_request_user()
    {
        var tools = Tools(UserA);
        var account = await tools.UpsertAccountAsync("Main", "checking", "eur", ct: Ct);
        await tools.AddTransactionAsync(account.Id, -1_250, "EUR", "Groceries", "market", new DateOnly(2026, 1, 10), Ct);
        await tools.SetBudgetAsync("groceries", "EUR", 40_000, Ct);

        var accounts = await tools.ListAccountsAsync(Ct);
        var query = await tools.QueryTransactionsAsync(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), ct: Ct);
        var status = await tools.BudgetStatusAsync("2026-01", ct: Ct);

        Assert.Equal(-1_250, Assert.Single(accounts.Items).BalanceMinor);
        Assert.Equal(new CurrencyTotal("EUR", 0, 1_250, -1_250, 1), Assert.Single(query.Totals));
        Assert.Equal(new BudgetStatusItem("groceries", "EUR", 40_000, 1_250, 38_750, 3.1), Assert.Single(status.Items));
        Assert.All(await _db.AllAsync<FinanceTransaction>(), t => Assert.Equal(UserA, t.UserId));
        Assert.Empty((await Tools(UserB).ListAccountsAsync(Ct)).Items);
        Assert.Empty((await Tools(UserB).QueryTransactionsAsync(ct: Ct)).Items);
    }

    [Fact]
    public async Task Another_users_account_cannot_receive_transactions()
    {
        var theirs = await Tools(UserB).UpsertAccountAsync("Theirs", "cash", "EUR", ct: Ct);

        var error = await Assert.ThrowsAsync<McpException>(() =>
            Tools(UserA).AddTransactionAsync(theirs.Id, -100, "EUR", "groceries", ct: Ct));

        Assert.Equal(ErrorCodes.FinanceAccountNotFound, error.Message);
        Assert.Empty(await _db.AllAsync<FinanceTransaction>());
    }

    [Fact]
    public async Task Currency_mismatch_is_a_tool_error_with_the_code()
    {
        var account = await Tools(UserA).UpsertAccountAsync("Main", "checking", "EUR", ct: Ct);

        var error = await Assert.ThrowsAsync<McpException>(() =>
            Tools(UserA).AddTransactionAsync(account.Id, -100, "USD", "groceries", ct: Ct));

        Assert.Equal(ErrorCodes.CurrencyMismatch, error.Message);
    }

    [Fact]
    public async Task Budget_status_month_errors_reach_the_model()
    {
        var error = await Assert.ThrowsAsync<McpException>(() => Tools(UserA).BudgetStatusAsync("next month", ct: Ct));

        Assert.Equal(ErrorCodes.FinanceMonthInvalid, error.Message);
    }

    [Fact]
    public void Every_tool_has_its_contract_name_and_a_description()
    {
        var tools = new[] { typeof(NoteTools), typeof(ReminderTools), typeof(FinanceTools) }
            .SelectMany(t => t.GetMethods())
            .Select(m => (Method: m, Tool: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(x => x.Tool is not null)
            .ToList();

        Assert.Equal(
            [
                "finance_account_list", "finance_account_upsert", "finance_budget_set", "finance_budget_status",
                "finance_transaction_add", "finance_transaction_query", "note_save", "note_search",
                "reminder_complete", "reminder_create", "reminder_list"
            ],
            tools.Select(x => x.Tool!.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, x => Assert.False(string.IsNullOrWhiteSpace(
            x.Method.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()?.Description)));
        Assert.All([typeof(NoteTools), typeof(ReminderTools), typeof(FinanceTools)],
            t => Assert.NotNull(t.GetCustomAttribute<McpServerToolTypeAttribute>()));
    }
}
