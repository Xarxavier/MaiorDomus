namespace Maiordomus.Application.Features.Reminders.CreateReminder;

public interface ICreateReminderHandler
{
    /// <summary>
    /// Schedules a reminder the server pushes to the user's channel when due. A due time more than a
    /// minute in the past is refused: it is almost always a wrongly resolved date, not an intent.
    /// </summary>
    Task<CreateReminderResponse> ExecuteAsync(CancellationToken ct, CreateReminderRequest request);
}
