namespace Maiordomus.Application.Features.Reminders.CompleteReminder;

public sealed record CompleteReminderResponse(Guid Id, DateTimeOffset CompletedAt);
