namespace Maiordomus.Application.Features.Finance.BudgetStatus;

/// <param name="Month">The month reported, as YYYY-MM.</param>
public sealed record BudgetStatusResponse(string Month, IReadOnlyList<BudgetStatusItem> Items);

/// <param name="SpentMinor">Expenses of the category in the month, as a positive number; income does not reduce it.</param>
/// <param name="RemainingMinor">Limit minus spent; negative when overspent.</param>
/// <param name="PercentUsed">Spent as a percentage of the limit, one decimal.</param>
public sealed record BudgetStatusItem(
    string Category,
    string Currency,
    long LimitMinor,
    long SpentMinor,
    long RemainingMinor,
    double PercentUsed);
