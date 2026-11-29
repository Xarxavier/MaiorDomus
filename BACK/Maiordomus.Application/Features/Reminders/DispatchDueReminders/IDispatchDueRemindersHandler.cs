namespace Maiordomus.Application.Features.Reminders.DispatchDueReminders;

public interface IDispatchDueRemindersHandler
{
    /// <summary>
    /// Pushes every due, not yet delivered reminder to its owner's channel. A reminder is marked
    /// notified only when the channel accepted it; otherwise the attempt is recorded and it is retried
    /// no sooner than <see cref="DispatchDueRemindersHandler.RetryInterval"/> later.
    /// </summary>
    Task<DispatchDueRemindersResponse> ExecuteAsync(CancellationToken ct, DispatchDueRemindersRequest request);
}
