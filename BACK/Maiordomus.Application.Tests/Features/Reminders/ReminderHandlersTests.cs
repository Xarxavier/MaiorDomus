using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Reminders.CompleteReminder;
using Maiordomus.Application.Features.Reminders.CreateReminder;
using Maiordomus.Application.Features.Reminders.ListReminders;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Reminders;

public class ReminderHandlersTests
{
    private static readonly Guid UserA = Guid.NewGuid();
    private static readonly Guid UserB = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateTimeOffset Now => _clock.GetUtcNow();

    private Task<CreateReminderResponse> Create(Guid user, string? text, DateTimeOffset dueAt) =>
        new CreateReminderHandler(_db.New(), _clock).ExecuteAsync(Ct, new CreateReminderRequest(user, text, dueAt));

    private Task<ListRemindersResponse> List(Guid user) =>
        new ListRemindersHandler(_db.New()).ExecuteAsync(Ct, new ListRemindersRequest(user));

    private Task<CompleteReminderResponse> Complete(Guid user, Guid id) =>
        new CompleteReminderHandler(_db.New(), _clock).ExecuteAsync(Ct, new CompleteReminderRequest(user, id));

    [Fact]
    public async Task Creates_a_reminder_stored_in_utc()
    {
        var due = new DateTimeOffset(2026, 1, 16, 9, 0, 0, TimeSpan.FromHours(2));

        var result = await Create(UserA, "  call the plumber ", due);

        Assert.Equal("call the plumber", result.Text);
        Assert.Equal(due, result.DueAt);
        Assert.Equal(TimeSpan.Zero, result.DueAt.Offset);
        var stored = Assert.Single(await _db.AllAsync<Reminder>());
        Assert.Equal(result.Id, stored.Id);
        Assert.Equal(UserA, stored.UserId);
        Assert.Equal(new DateTimeOffset(2026, 1, 16, 7, 0, 0, TimeSpan.Zero), stored.DueAt);
        Assert.Equal(Now, stored.CreatedAt);
        Assert.Null(stored.NotifiedAt);
        Assert.Null(stored.LastAttemptAt);
        Assert.Null(stored.CompletedAt);
    }

    [Fact]
    public async Task Accepts_a_due_time_less_than_a_minute_in_the_past()
    {
        // The model resolves "now" from the conversation, which can lag the server by a few seconds.
        var result = await Create(UserA, "now", Now.AddSeconds(-59));

        Assert.Equal(Now.AddSeconds(-59), result.DueAt);
    }

    [Fact]
    public async Task Refuses_a_due_time_more_than_a_minute_in_the_past()
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => Create(UserA, "late", Now.AddSeconds(-61)));

        Assert.Equal(ErrorCodes.ReminderInPast, error.Code);
        Assert.Empty(await _db.AllAsync<Reminder>());
    }

    [Theory]
    [InlineData(null, ErrorCodes.ReminderTextRequired)]
    [InlineData("  ", ErrorCodes.ReminderTextRequired)]
    public async Task Refuses_an_empty_text(string? text, string code)
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => Create(UserA, text, Now.AddHours(1)));

        Assert.Equal(code, error.Code);
        Assert.Empty(await _db.AllAsync<Reminder>());
    }

    [Fact]
    public async Task Refuses_a_too_long_text()
    {
        var text = new string('r', CreateReminderHandler.MaxTextLength + 1);

        var error = await Assert.ThrowsAsync<BusinessException>(() => Create(UserA, text, Now.AddHours(1)));

        Assert.Equal(ErrorCodes.ReminderTextTooLong, error.Code);
        Assert.Empty(await _db.AllAsync<Reminder>());
    }

    [Fact]
    public async Task Lists_the_callers_pending_reminders_by_due_time()
    {
        var later = await Create(UserA, "later", Now.AddDays(2));
        var sooner = await Create(UserA, "sooner", Now.AddHours(1));
        var done = await Create(UserA, "done", Now.AddHours(3));
        await Create(UserB, "theirs", Now.AddHours(1));
        await Complete(UserA, done.Id);

        var result = await List(UserA);

        Assert.Equal([sooner.Id, later.Id], result.Items.Select(i => i.Id));
        Assert.Equal("sooner", result.Items[0].Text);
        Assert.Equal(Now.AddHours(1), result.Items[0].DueAt);
        Assert.Null(result.Items[0].NotifiedAt);
    }

    [Fact]
    public async Task Completing_records_the_time_and_hides_it_from_the_list()
    {
        var created = await Create(UserA, "pay rent", Now.AddHours(1));

        await Complete(UserA, created.Id);

        Assert.Equal(Now, Assert.Single(await _db.AllAsync<Reminder>()).CompletedAt);
        Assert.Empty((await List(UserA)).Items);
    }

    [Fact]
    public async Task Another_users_or_an_already_completed_reminder_is_not_found()
    {
        var created = await Create(UserA, "pay rent", Now.AddHours(1));

        var foreign = await Assert.ThrowsAsync<NotFoundException>(() => Complete(UserB, created.Id));
        Assert.Equal(ErrorCodes.ReminderNotFound, foreign.Code);
        Assert.Null(Assert.Single(await _db.AllAsync<Reminder>()).CompletedAt);

        await Complete(UserA, created.Id);
        var again = await Assert.ThrowsAsync<NotFoundException>(() => Complete(UserA, created.Id));
        Assert.Equal(ErrorCodes.ReminderNotFound, again.Code);
    }
}
