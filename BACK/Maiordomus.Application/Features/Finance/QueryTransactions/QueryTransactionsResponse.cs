namespace Maiordomus.Application.Features.Finance.QueryTransactions;

/// <param name="Items">Newest first, capped by the request limit.</param>
/// <param name="Totals">One row per currency, over every matching transaction.</param>
/// <param name="ByCategory">One row per category and currency, over every matching transaction.</param>
/// <param name="Truncated">True when more transactions matched than <paramref name="Items"/> holds.</param>
public sealed record QueryTransactionsResponse(
    IReadOnlyList<TransactionItem> Items,
    IReadOnlyList<CurrencyTotal> Totals,
    IReadOnlyList<CategoryTotal> ByCategory,
    bool Truncated);

public sealed record TransactionItem(
    Guid Id,
    Guid AccountId,
    string AccountName,
    long AmountMinor,
    string Currency,
    string Category,
    string? Description,
    DateOnly OccurredOn);

/// <param name="IncomeMinor">Sum of positive amounts.</param>
/// <param name="ExpenseMinor">Sum of negative amounts, as a positive number.</param>
/// <param name="NetMinor">Income minus expenses.</param>
public sealed record CurrencyTotal(string Currency, long IncomeMinor, long ExpenseMinor, long NetMinor, int Count);

/// <param name="NetMinor">Signed sum: negative when the category is mostly spending.</param>
public sealed record CategoryTotal(string Category, string Currency, long NetMinor, int Count);
