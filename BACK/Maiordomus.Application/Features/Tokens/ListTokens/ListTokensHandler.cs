using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Tokens.ListTokens;

public sealed class ListTokensHandler(IMaiordomusDb db) : IListTokensHandler
{
    public async Task<ListTokensResponse> ExecuteAsync(CancellationToken ct, ListTokensRequest request)
    {
        var items = await db.Set<PersonalAccessToken>()
            .Where(t => t.UserId == request.UserId && t.RevokedAt == null)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new TokenItem(t.Id, t.Name, t.CreatedAt, t.LastUsedAt))
            .ToListAsync(ct);

        return new ListTokensResponse(items);
    }
}
