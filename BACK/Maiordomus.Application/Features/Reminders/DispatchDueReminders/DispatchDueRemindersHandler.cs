using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Application.Features.Reminders.DispatchDueReminders;

public sealed class DispatchDueRemindersHandler(
    IMaiordomusDb db,
    IUserNotifier notifier,
    TimeProvider time,
    ILogger<DispatchDueRemindersHandler> logger) : IDispatchDueRemindersHandler
{
    /// <summary>A user without a reachable channel is not hammered every tick; ten minutes late is still useful.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(10);

    /// <summary>Bounds one run; the rest are picked up by the next tick.</summary>
    public const int BatchSize = 100;

    public const string Prefix = "⏰ ";

    public async Task<DispatchDueRemindersResponse> ExecuteAsync(CancellationToken ct, DispatchDueRemindersRequest request)
    {
        var now = time.GetUtcNow();
        var retryBefore = now - RetryInterval;
        var due = await db.Set<Reminder>()
            .AsTracking()
            .Where(r => r.CompletedAt == null && r.NotifiedAt == null && r.DueAt <= now
                && (r.LastAttemptAt == null || r.LastAttemptAt <= retryBefore))
            .OrderBy(r => r.DueAt)
            .ThenBy(r => r.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        int notified = 0, undelivered = 0;
        foreach (var reminder in due)
        {
            if (await TryNotifyAsync(reminder, ct))
            {
                reminder.NotifiedAt = now;
                notified++;
            }
            else
            {
                reminder.LastAttemptAt = now;
                undelivered++;
            }

            // Saved one by one: a crash mid-batch must not push already delivered reminders again.
            await db.SaveChangesAsync(ct);
        }

        return new DispatchDueRemindersResponse(notified, undelivered);
    }

    private async Task<bool> TryNotifyAsync(Reminder reminder, CancellationToken ct)
    {
        try
        {
            return await notifier.NotifyAsync(reminder.UserId, Prefix + reminder.Text, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One broken channel must not block every other user's reminders. The text is private: log ids only.
            logger.LogWarning(ex, "Pushing reminder {ReminderId} to user {UserId} failed.", reminder.Id, reminder.UserId);
            return false;
        }
    }
}
