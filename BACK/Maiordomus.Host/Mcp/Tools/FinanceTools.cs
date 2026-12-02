using System.ComponentModel;
using Maiordomus.Application.Features.Finance.AddTransaction;
using Maiordomus.Application.Features.Finance.BudgetStatus;
using Maiordomus.Application.Features.Finance.ListAccounts;
using Maiordomus.Application.Features.Finance.QueryTransactions;
using Maiordomus.Application.Features.Finance.SetBudget;
using Maiordomus.Application.Features.Finance.UpsertAccount;
using Maiordomus.Host.Security;
using ModelContextProtocol.Server;

namespace Maiordomus.Host.Mcp.Tools;

/// <summary>
/// Finance tools. Every amount is an integer in minor units (cents) so the model never sends
/// floating-point money; the descriptions say so on every amount.
/// </summary>
[McpServerToolType]
public sealed class FinanceTools(
    IUpsertAccountHandler upsertAccount,
    IListAccountsHandler listAccounts,
    IAddTransactionHandler addTransaction,
    IQueryTransactionsHandler queryTransactions,
    ISetBudgetHandler setBudget,
    IBudgetStatusHandler budgetStatus,
    IHttpContextAccessor http)
{
    private const string CurrencyHelp = "ISO 4217 currency code, e.g. EUR or USD.";
    private const string CategoryHelp = "Short lowercase word, e.g. groceries, rent, transport, salary; reuse the user's existing categories.";

    private Guid UserId => (http.HttpContext ?? throw new InvalidOperationException("MCP tools run inside an HTTP request.")).User.GetUserId();

    [McpServerTool(Name = "finance_account_upsert")]
    [Description("Create an account, or update the user's account with the same id or, without id, the same name (ignoring case). "
        + "Only when the user asks or confirms. The currency cannot change once the account has transactions (msnFinanceAccountCurrencyLocked).")]
    public Task<UpsertAccountResponse> UpsertAccountAsync(
        [Description("Account name, unique per user ignoring case; at most 100 characters.")] string name,
        [Description("One of: checking, savings, cash, credit, investment, other.")] string type,
        [Description(CurrencyHelp + " Every transaction of the account uses it.")] string currency,
        [Description("Id of an existing account to update or rename (from finance_account_list); omit to match by name.")] Guid? id = null,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => upsertAccount.ExecuteAsync(ct, new UpsertAccountRequest(UserId, id, name, type, currency)));

    [McpServerTool(Name = "finance_account_list", ReadOnly = true)]
    [Description("List the user's accounts with id, type, currency and balanceMinor: the sum of recorded transactions "
        + "in minor units (cents) of the account currency. Report only these numbers; never invent balances.")]
    public Task<ListAccountsResponse> ListAccountsAsync(CancellationToken ct = default) =>
        ToolErrors.Run(() => listAccounts.ExecuteAsync(ct, new ListAccountsRequest(UserId)));

    [McpServerTool(Name = "finance_transaction_add")]
    [Description("Record a movement on one of the user's accounts. amountMinor is an integer in minor units: 12.50 EUR is -1250 "
        + "for an expense or 1250 for income. The currency must equal the account currency, otherwise msnCurrencyMismatch.")]
    public Task<AddTransactionResponse> AddTransactionAsync(
        [Description("Id of the account, from finance_account_list.")] Guid accountId,
        [Description("Signed integer in minor units (cents): negative for expenses, positive for income; never zero.")] long amountMinor,
        [Description(CurrencyHelp + " Must be the account currency.")] string currency,
        [Description(CategoryHelp)] string category,
        [Description("Optional free text, at most 500 characters.")] string? description = null,
        [Description("Day it happened as YYYY-MM-DD in the user's time zone; omit for today (UTC).")] DateOnly? occurredOn = null,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => addTransaction.ExecuteAsync(ct,
            new AddTransactionRequest(UserId, accountId, amountMinor, currency, category, description, occurredOn)));

    [McpServerTool(Name = "finance_transaction_query", ReadOnly = true)]
    [Description("Query the user's transactions, newest first, with server-computed totals per currency "
        + "(incomeMinor, expenseMinor, netMinor) and per category and currency (netMinor), all in minor units (cents). "
        + "Totals cover every match even when items are truncated. Mention the period you used.")]
    public Task<QueryTransactionsResponse> QueryTransactionsAsync(
        [Description("First day included, YYYY-MM-DD; omit for no lower bound.")] DateOnly? from = null,
        [Description("Last day included, YYYY-MM-DD; omit for no upper bound.")] DateOnly? to = null,
        [Description("Only this account (id from finance_account_list).")] Guid? accountId = null,
        [Description("Only this category.")] string? category = null,
        [Description("Maximum items returned, default 100, at most 500.")] int? limit = null,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => queryTransactions.ExecuteAsync(ct,
            new QueryTransactionsRequest(UserId, from, to, accountId, category, limit)));

    [McpServerTool(Name = "finance_budget_set")]
    [Description("Create or replace the user's monthly budget for a category in a currency. limitMinor is in minor units: 400.00 EUR is 40000.")]
    public Task<SetBudgetResponse> SetBudgetAsync(
        [Description(CategoryHelp)] string category,
        [Description(CurrencyHelp)] string currency,
        [Description("Monthly limit as a positive integer in minor units (cents).")] long limitMinor,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => setBudget.ExecuteAsync(ct, new SetBudgetRequest(UserId, category, currency, limitMinor)));

    [McpServerTool(Name = "finance_budget_status", ReadOnly = true)]
    [Description("Budget consumption for one calendar month: limitMinor, spentMinor (expenses only, as a positive number), "
        + "remainingMinor (negative when overspent) in minor units, and percentUsed. Warn the user above 80%.")]
    public Task<BudgetStatusResponse> BudgetStatusAsync(
        [Description("Month as YYYY-MM; omit for the current month (UTC).")] string? month = null,
        [Description("Only this category's budgets; omit for all.")] string? category = null,
        CancellationToken ct = default) =>
        ToolErrors.Run(() => budgetStatus.ExecuteAsync(ct, new BudgetStatusRequest(UserId, month, category)));
}
