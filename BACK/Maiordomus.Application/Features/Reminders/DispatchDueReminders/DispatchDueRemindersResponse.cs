namespace Maiordomus.Application.Features.Reminders.DispatchDueReminders;

/// <param name="Notified">Reminders the channel accepted in this run.</param>
/// <param name="Undelivered">Reminders attempted but not accepted; they are retried later.</param>
public sealed record DispatchDueRemindersResponse(int Notified, int Undelivered);
