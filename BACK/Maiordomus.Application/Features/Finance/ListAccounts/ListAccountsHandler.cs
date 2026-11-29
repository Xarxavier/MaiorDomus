using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Finance.ListAccounts;

public sealed class ListAccountsHandler(IMaiordomusDb db) : IListAccountsHandler
{
    public async Task<ListAccountsResponse> ExecuteAsync(CancellationToken ct, ListAccountsRequest request)
    {
        var accounts = await db.Set<FinanceAccount>()
            .Where(a => a.UserId == request.UserId)
            .ToListAsync(ct);

        var balances = await db.Set<FinanceTransaction>()
            .Where(t => t.UserId == request.UserId)
            .GroupBy(t => t.AccountId)
            .Select(g => new { AccountId = g.Key, Balance = g.Sum(t => t.AmountMinor) })
            .ToDictionaryAsync(b => b.AccountId, b => b.Balance, ct);

        var items = accounts
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Select(a => new AccountItem(a.Id, a.Name, a.Type, a.Currency, balances.GetValueOrDefault(a.Id)))
            .ToList();

        return new ListAccountsResponse(items);
    }
}
