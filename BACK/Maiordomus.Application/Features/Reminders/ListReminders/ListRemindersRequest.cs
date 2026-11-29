namespace Maiordomus.Application.Features.Reminders.ListReminders;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
public sealed record ListRemindersRequest(Guid UserId);
