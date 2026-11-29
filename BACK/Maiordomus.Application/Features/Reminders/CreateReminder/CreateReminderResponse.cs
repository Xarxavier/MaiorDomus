namespace Maiordomus.Application.Features.Reminders.CreateReminder;

/// <param name="DueAt">In UTC, so the model converts it back to the user's time zone itself.</param>
public sealed record CreateReminderResponse(Guid Id, string Text, DateTimeOffset DueAt);
