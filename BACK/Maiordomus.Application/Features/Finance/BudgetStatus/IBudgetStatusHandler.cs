namespace Maiordomus.Application.Features.Finance.BudgetStatus;

public interface IBudgetStatusHandler
{
    /// <summary>
    /// Consumption of the caller's budgets in one calendar month: spending across every account in the
    /// budget's category and currency, from the first to the last day of the month.
    /// </summary>
    Task<BudgetStatusResponse> ExecuteAsync(CancellationToken ct, BudgetStatusRequest request);
}
