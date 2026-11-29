using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Reminders.CompleteReminder;

public sealed class CompleteReminderHandler(IMaiordomusDb db, TimeProvider time) : ICompleteReminderHandler
{
    public async Task<CompleteReminderResponse> ExecuteAsync(CancellationToken ct, CompleteReminderRequest request)
    {
        var reminder = await db.Set<Reminder>()
            .AsTracking()
            .SingleOrDefaultAsync(r => r.Id == request.ReminderId && r.UserId == request.UserId && r.CompletedAt == null, ct)
            ?? throw new NotFoundException(ErrorCodes.ReminderNotFound);

        var now = time.GetUtcNow();
        reminder.CompletedAt = now;
        await db.SaveChangesAsync(ct);
        return new CompleteReminderResponse(reminder.Id, now);
    }
}
