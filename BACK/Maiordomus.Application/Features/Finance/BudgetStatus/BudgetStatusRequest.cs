namespace Maiordomus.Application.Features.Finance.BudgetStatus;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="Month">Calendar month as YYYY-MM; null means the current month in UTC.</param>
/// <param name="Category">Only this category's budgets; null means every budget.</param>
public sealed record BudgetStatusRequest(Guid UserId, string? Month, string? Category);
