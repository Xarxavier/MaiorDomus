using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Memory.GetContext;

public sealed class GetContextHandler(IMaiordomusDb db) : IGetContextHandler
{
    public const int DefaultLimit = 20;

    /// <summary>
    /// Characters of titles plus previews per context. Context is loaded at the start of every session,
    /// so it must stay small enough not to crowd out the conversation itself.
    /// </summary>
    public const int CharacterBudget = 4000;

    public async Task<GetContextResponse> ExecuteAsync(CancellationToken ct, GetContextRequest request)
    {
        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, DefaultLimit);

        // One extra row tells whether anything was left out.
        var rows = await db.Set<Observation>()
            .Where(o => o.UserId == request.UserId && o.DeletedAt == null)
            .OrderByDescending(o => o.Pinned)
            .ThenByDescending(o => o.UpdatedAt)
            .ThenByDescending(o => o.Id)
            .Take(limit + 1)
            .ToListAsync(ct);

        var items = new List<ObservationSummary>();
        var used = 0;
        foreach (var row in rows.Take(limit))
        {
            var item = ObservationSummary.From(row);
            var cost = item.Title.Length + item.Preview.Length;
            if (used + cost > CharacterBudget && items.Count > 0)
            {
                break;
            }

            items.Add(item);
            used += cost;
        }

        return new GetContextResponse(items, rows.Count > items.Count);
    }
}
