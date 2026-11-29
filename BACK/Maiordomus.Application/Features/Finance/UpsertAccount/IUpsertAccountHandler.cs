namespace Maiordomus.Application.Features.Finance.UpsertAccount;

public interface IUpsertAccountHandler
{
    /// <summary>
    /// Creates an account or updates the caller's account with the same id, or else the same name
    /// ignoring case. The currency is locked once the account has transactions, because every
    /// transaction is in the account's currency.
    /// </summary>
    Task<UpsertAccountResponse> ExecuteAsync(CancellationToken ct, UpsertAccountRequest request);
}
