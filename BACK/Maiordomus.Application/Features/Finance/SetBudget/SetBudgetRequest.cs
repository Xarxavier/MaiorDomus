namespace Maiordomus.Application.Features.Finance.SetBudget;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="LimitMinor">Monthly limit in minor units; positive.</param>
public sealed record SetBudgetRequest(Guid UserId, string? Category, string? Currency, long LimitMinor);
