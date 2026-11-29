namespace Maiordomus.Application.Features.Reminders.CreateReminder;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="DueAt">The exact moment to remind, with its offset; stored in UTC.</param>
public sealed record CreateReminderRequest(Guid UserId, string? Text, DateTimeOffset DueAt);
