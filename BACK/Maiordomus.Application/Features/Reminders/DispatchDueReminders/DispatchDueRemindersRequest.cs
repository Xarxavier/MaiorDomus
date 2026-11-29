namespace Maiordomus.Application.Features.Reminders.DispatchDueReminders;

/// <summary>Runs for every user at once: it is called by the server's background worker, never by a user.</summary>
public sealed record DispatchDueRemindersRequest;
