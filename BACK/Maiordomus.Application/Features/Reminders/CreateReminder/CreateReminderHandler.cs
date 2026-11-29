using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;

namespace Maiordomus.Application.Features.Reminders.CreateReminder;

public sealed class CreateReminderHandler(IMaiordomusDb db, TimeProvider time) : ICreateReminderHandler
{
    public const int MaxTextLength = 1_000;

    /// <summary>"Remind me now" resolved by the model can lag the server clock by a few seconds.</summary>
    public static readonly TimeSpan PastTolerance = TimeSpan.FromMinutes(1);

    public async Task<CreateReminderResponse> ExecuteAsync(CancellationToken ct, CreateReminderRequest request)
    {
        var text = request.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            throw new BusinessException(ErrorCodes.ReminderTextRequired);
        }

        if (text.Length > MaxTextLength)
        {
            throw new BusinessException(ErrorCodes.ReminderTextTooLong);
        }

        var now = time.GetUtcNow();
        var dueAt = request.DueAt.ToUniversalTime();
        if (dueAt < now - PastTolerance)
        {
            throw new BusinessException(ErrorCodes.ReminderInPast);
        }

        var reminder = new Reminder
        {
            Id = Guid.CreateVersion7(now),
            UserId = request.UserId,
            Text = text,
            DueAt = dueAt,
            CreatedAt = now
        };
        db.Set<Reminder>().Add(reminder);
        await db.SaveChangesAsync(ct);

        return new CreateReminderResponse(reminder.Id, reminder.Text, reminder.DueAt);
    }
}
