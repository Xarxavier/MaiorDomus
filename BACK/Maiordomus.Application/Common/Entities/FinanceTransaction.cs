namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// One movement of money. Amounts are signed integer minor units (cents): expenses negative, income
/// positive, so totals are plain sums and never suffer floating-point rounding.
/// </summary>
public class FinanceTransaction
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid AccountId { get; set; }
    public long AmountMinor { get; set; }

    /// <summary>Always the account's currency; kept on the row so totals group without a join.</summary>
    public string Currency { get; set; } = string.Empty;

    /// <summary>Lowercase and trimmed, so budgets and filters match it exactly.</summary>
    public string Category { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>The calendar day the user says it happened, independent of time zones.</summary>
    public DateOnly OccurredOn { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
