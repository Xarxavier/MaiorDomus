namespace Maiordomus.Application.Features.Reminders.ListReminders;

public interface IListRemindersHandler
{
    /// <summary>The caller's reminders not completed yet, soonest first.</summary>
    Task<ListRemindersResponse> ExecuteAsync(CancellationToken ct, ListRemindersRequest request);
}
