namespace Maiordomus.Application.Features.Finance.QueryTransactions;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="From">First day included; null means no lower bound.</param>
/// <param name="To">Last day included; null means no upper bound.</param>
/// <param name="Limit">Maximum items returned (default 100, at most 500); totals always cover every match.</param>
public sealed record QueryTransactionsRequest(
    Guid UserId,
    DateOnly? From,
    DateOnly? To,
    Guid? AccountId,
    string? Category,
    int? Limit);
