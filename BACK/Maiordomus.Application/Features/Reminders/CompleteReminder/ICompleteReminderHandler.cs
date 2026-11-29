namespace Maiordomus.Application.Features.Reminders.CompleteReminder;

public interface ICompleteReminderHandler
{
    /// <summary>
    /// Marks one of the caller's pending reminders as done; it is no longer listed or pushed. Another
    /// user's reminder, or one already completed, is not found.
    /// </summary>
    Task<CompleteReminderResponse> ExecuteAsync(CancellationToken ct, CompleteReminderRequest request);
}
