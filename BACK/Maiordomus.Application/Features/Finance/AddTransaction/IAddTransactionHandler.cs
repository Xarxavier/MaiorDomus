namespace Maiordomus.Application.Features.Finance.AddTransaction;

public interface IAddTransactionHandler
{
    /// <summary>
    /// Records a movement on one of the caller's accounts. The currency must match the account's, so a
    /// misunderstood currency is refused instead of silently corrupting balances.
    /// </summary>
    Task<AddTransactionResponse> ExecuteAsync(CancellationToken ct, AddTransactionRequest request);
}
