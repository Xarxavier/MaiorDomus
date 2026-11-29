namespace Maiordomus.Application.Features.Finance.QueryTransactions;

public interface IQueryTransactionsHandler
{
    /// <summary>
    /// The caller's transactions matching the filters, with totals computed by the server so the
    /// assistant reports sums instead of adding numbers itself.
    /// </summary>
    Task<QueryTransactionsResponse> ExecuteAsync(CancellationToken ct, QueryTransactionsRequest request);
}
