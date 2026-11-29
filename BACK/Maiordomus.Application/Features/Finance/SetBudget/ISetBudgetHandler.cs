namespace Maiordomus.Application.Features.Finance.SetBudget;

public interface ISetBudgetHandler
{
    /// <summary>Creates or replaces the caller's monthly budget for a category and currency.</summary>
    Task<SetBudgetResponse> ExecuteAsync(CancellationToken ct, SetBudgetRequest request);
}
