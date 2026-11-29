namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// Where money is held (a bank account, cash, a card). Every transaction of an account is in the
/// account's currency, so an account's totals never mix currencies.
/// </summary>
public class FinanceAccount
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }

    /// <summary>Unique per user ignoring case, so "Main" and "main" are the same account.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>One of checking, savings, cash, credit, investment, other.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>ISO 4217 code, uppercase.</summary>
    public string Currency { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
