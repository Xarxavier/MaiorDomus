namespace Maiordomus.Application.Features.Finance.AddTransaction;

/// <summary>Everything the assistant needs to confirm the movement in one line.</summary>
public sealed record AddTransactionResponse(
    Guid Id,
    Guid AccountId,
    string AccountName,
    long AmountMinor,
    string Currency,
    string Category,
    string? Description,
    DateOnly OccurredOn);
