namespace Maiordomus.Application.Features.Finance.AddTransaction;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="AmountMinor">Signed minor units: expenses negative, income positive; never zero.</param>
/// <param name="Currency">ISO 4217 code; must be the account's currency.</param>
/// <param name="OccurredOn">The day it happened; null means today in UTC.</param>
public sealed record AddTransactionRequest(
    Guid UserId,
    Guid AccountId,
    long AmountMinor,
    string? Currency,
    string? Category,
    string? Description,
    DateOnly? OccurredOn);
