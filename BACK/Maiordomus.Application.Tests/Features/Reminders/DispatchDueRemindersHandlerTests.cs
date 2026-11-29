using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Reminders.DispatchDueReminders;
using Maiordomus.Application.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maiordomus.Application.Tests.Features.Reminders;

public class DispatchDueRemindersHandlerTests
{
    private static readonly Guid UserA = Guid.NewGuid();
    private static readonly Guid UserB = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeNotifier _notifier = new();

    private DateTimeOffset Now => _clock.GetUtcNow();

    private Task<DispatchDueRemindersResponse> Dispatch() =>
        new DispatchDueRemindersHandler(_db.New(), _notifier, _clock, NullLogger<DispatchDueRemindersHandler>.Instance)
            .ExecuteAsync(TestContext.Current.CancellationToken, new DispatchDueRemindersRequest());

    private Reminder Reminder(Guid user, string text, DateTimeOffset dueAt) => new()
    {
        Id = Guid.NewGuid(),
        UserId = user,
        Text = text,
        DueAt = dueAt,
        CreatedAt = Now.AddHours(-1)
    };

    private async Task<Reminder> Stored(Guid id) => (await _db.AllAsync<Reminder>()).Single(r => r.Id == id);

    [Fact]
    public async Task Pushes_due_reminders_to_their_owner_and_marks_them_notified()
    {
        var dueA = Reminder(UserA, "call the bank", Now.AddMinutes(-5));
        var dueB = Reminder(UserB, "water the plants", Now);
        await _db.AddAsync(dueA, dueB);

        var result = await Dispatch();

        Assert.Equal(new DispatchDueRemindersResponse(2, 0), result);
        Assert.Equal([(UserA, "⏰ call the bank"), (UserB, "⏰ water the plants")], _notifier.Sent);
        Assert.Equal(Now, (await Stored(dueA.Id)).NotifiedAt);
        Assert.Equal(Now, (await Stored(dueB.Id)).NotifiedAt);
        Assert.Null((await Stored(dueA.Id)).LastAttemptAt);
    }

    [Fact]
    public async Task Ignores_future_completed_and_already_notified_reminders()
    {
        var future = Reminder(UserA, "future", Now.AddSeconds(1));
        var completed = Reminder(UserA, "completed", Now.AddMinutes(-1));
        completed.CompletedAt = Now.AddMinutes(-2);
        var notified = Reminder(UserA, "notified", Now.AddMinutes(-1));
        notified.NotifiedAt = Now.AddMinutes(-1);
        await _db.AddAsync(future, completed, notified);

        var result = await Dispatch();

        Assert.Equal(new DispatchDueRemindersResponse(0, 0), result);
        Assert.Empty(_notifier.Sent);
    }

    [Fact]
    public async Task Does_not_send_twice()
    {
        await _db.AddAsync(Reminder(UserA, "once", Now));

        await Dispatch();
        _clock.Advance(TimeSpan.FromMinutes(30));
        await Dispatch();

        Assert.Single(_notifier.Sent);
    }

    [Fact]
    public async Task An_undelivered_reminder_stays_pending_and_records_the_attempt()
    {
        var due = Reminder(UserA, "no channel yet", Now);
        await _db.AddAsync(due);
        _notifier.Accepts = false;

        var result = await Dispatch();

        Assert.Equal(new DispatchDueRemindersResponse(0, 1), result);
        var stored = await Stored(due.Id);
        Assert.Null(stored.NotifiedAt);
        Assert.Equal(Now, stored.LastAttemptAt);
    }

    [Fact]
    public async Task Retries_an_undelivered_reminder_at_most_every_ten_minutes()
    {
        var due = Reminder(UserA, "retry me", Now);
        await _db.AddAsync(due);
        _notifier.Accepts = false;
        await Dispatch();
        var firstAttempt = Now;

        _clock.Advance(DispatchDueRemindersHandler.RetryInterval - TimeSpan.FromSeconds(1));
        Assert.Equal(new DispatchDueRemindersResponse(0, 0), await Dispatch());
        Assert.Single(_notifier.Sent);
        Assert.Equal(firstAttempt, (await Stored(due.Id)).LastAttemptAt);

        _clock.Advance(TimeSpan.FromSeconds(1));
        _notifier.Accepts = true;
        Assert.Equal(new DispatchDueRemindersResponse(1, 0), await Dispatch());
        Assert.Equal(2, _notifier.Sent.Count);
        Assert.Equal(Now, (await Stored(due.Id)).NotifiedAt);
    }

    [Fact]
    public async Task A_notifier_failure_counts_as_undelivered_and_does_not_stop_the_batch()
    {
        var broken = Reminder(UserA, "broken", Now.AddMinutes(-2));
        var fine = Reminder(UserB, "fine", Now.AddMinutes(-1));
        await _db.AddAsync(broken, fine);
        _notifier.ThrowFor = UserA;

        var result = await Dispatch();

        Assert.Equal(new DispatchDueRemindersResponse(1, 1), result);
        Assert.Equal(Now, (await Stored(broken.Id)).LastAttemptAt);
        Assert.Null((await Stored(broken.Id)).NotifiedAt);
        Assert.Equal(Now, (await Stored(fine.Id)).NotifiedAt);
    }

    private sealed class FakeNotifier : IUserNotifier
    {
        public List<(Guid UserId, string Text)> Sent { get; } = [];

        public bool Accepts { get; set; } = true;

        public Guid? ThrowFor { get; set; }

        public Task<bool> NotifyAsync(Guid userId, string text, CancellationToken ct)
        {
            Sent.Add((userId, text));
            if (userId == ThrowFor)
            {
                throw new InvalidOperationException("channel down");
            }

            return Task.FromResult(Accepts);
        }
    }
}
