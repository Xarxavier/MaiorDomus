namespace Maiordomus.Application.Features.Finance.SetBudget;

/// <param name="Created">False when an existing budget's limit was replaced.</param>
public sealed record SetBudgetResponse(Guid Id, string Category, string Currency, long LimitMinor, bool Created);
