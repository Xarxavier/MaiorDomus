namespace Maiordomus.Application.Features.Reminders.ListReminders;

public sealed record ListRemindersResponse(IReadOnlyList<ReminderItem> Items);

/// <param name="NotifiedAt">When it was already pushed to the user; it stays pending until completed.</param>
public sealed record ReminderItem(Guid Id, string Text, DateTimeOffset DueAt, DateTimeOffset? NotifiedAt);
