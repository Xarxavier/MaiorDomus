namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// A monthly spending limit for one category in one currency. Unique per user, category and currency:
/// setting it again replaces the limit instead of stacking budgets.
/// </summary>
public class FinanceBudget
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Category { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public long LimitMinor { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
