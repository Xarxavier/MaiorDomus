namespace Maiordomus.Application.Features.Reminders.CompleteReminder;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
public sealed record CompleteReminderRequest(Guid UserId, Guid ReminderId);
