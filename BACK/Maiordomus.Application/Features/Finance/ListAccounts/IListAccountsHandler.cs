namespace Maiordomus.Application.Features.Finance.ListAccounts;

public interface IListAccountsHandler
{
    /// <summary>
    /// The caller's accounts by name, each with the balance of its recorded transactions. The balance
    /// is what Maiordomus knows, not what the bank says.
    /// </summary>
    Task<ListAccountsResponse> ExecuteAsync(CancellationToken ct, ListAccountsRequest request);
}
