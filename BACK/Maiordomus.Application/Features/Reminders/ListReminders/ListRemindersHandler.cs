using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Reminders.ListReminders;

public sealed class ListRemindersHandler(IMaiordomusDb db) : IListRemindersHandler
{
    /// <summary>A bound on the tool reply; nobody keeps more pending reminders in a chat.</summary>
    public const int MaxResults = 100;

    public async Task<ListRemindersResponse> ExecuteAsync(CancellationToken ct, ListRemindersRequest request)
    {
        var items = await db.Set<Reminder>()
            .Where(r => r.UserId == request.UserId && r.CompletedAt == null)
            .OrderBy(r => r.DueAt)
            .ThenBy(r => r.Id)
            .Take(MaxResults)
            .Select(r => new ReminderItem(r.Id, r.Text, r.DueAt, r.NotifiedAt))
            .ToListAsync(ct);

        return new ListRemindersResponse(items);
    }
}
