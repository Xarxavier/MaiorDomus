using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Notes.SaveNote;
using Maiordomus.Application.Features.Notes.SearchNotes;
using Maiordomus.Application.Features.Reminders.CompleteReminder;
using Maiordomus.Application.Features.Reminders.CreateReminder;
using Maiordomus.Application.Features.Reminders.ListReminders;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Mcp.Tools;
using ModelContextProtocol;

namespace Maiordomus.Application.Tests.Features.McpTools;

public class NoteAndReminderToolsTests
{
    private static readonly Guid UserA = Guid.NewGuid();
    private static readonly Guid UserB = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NoteTools Notes(Guid user) =>
        new(new SaveNoteHandler(_db.New(), _clock), new SearchNotesHandler(_db.New()), ToolUser.For(user));

    private ReminderTools Reminders(Guid user) =>
        new(new CreateReminderHandler(_db.New(), _clock), new ListRemindersHandler(_db.New()),
            new CompleteReminderHandler(_db.New(), _clock), ToolUser.For(user));

    [Fact]
    public async Task Note_tools_act_for_the_request_user_only()
    {
        var saved = await Notes(UserA).SaveAsync("Groceries", "milk", ct: Ct);
        await Notes(UserB).SaveAsync("Groceries", "theirs", ct: Ct);

        var found = await Notes(UserA).SearchAsync("groceries", Ct);

        Assert.Equal(UserA, (await _db.AllAsync<Note>()).Single(n => n.Id == saved.Id).UserId);
        Assert.Equal([saved.Id], found.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task Note_save_with_an_id_updates_and_another_users_id_is_a_tool_error_with_the_code()
    {
        var saved = await Notes(UserA).SaveAsync("Groceries", "milk", ct: Ct);

        var updated = await Notes(UserA).SaveAsync("Groceries", "milk, eggs", saved.Id, Ct);
        var error = await Assert.ThrowsAsync<McpException>(() => Notes(UserB).SaveAsync("x", "y", saved.Id, Ct));

        Assert.False(updated.Created);
        Assert.Equal(ErrorCodes.NoteNotFound, error.Message);
        Assert.Equal("milk, eggs", Assert.Single(await _db.AllAsync<Note>()).Content);
    }

    [Fact]
    public async Task Note_validation_codes_reach_the_model()
    {
        var error = await Assert.ThrowsAsync<McpException>(() => Notes(UserA).SaveAsync(" ", "content", ct: Ct));

        Assert.Equal(ErrorCodes.NoteTitleRequired, error.Message);
    }

    [Fact]
    public async Task Reminder_tools_create_list_and_complete_for_the_request_user()
    {
        var due = new DateTimeOffset(2026, 1, 16, 10, 0, 0, TimeSpan.FromHours(1));
        var created = await Reminders(UserA).CreateAsync("dentist", due, Ct);
        await Reminders(UserB).CreateAsync("theirs", due, Ct);

        var listed = await Reminders(UserA).ListAsync(Ct);
        Assert.Equal([created.Id], listed.Items.Select(i => i.Id));
        Assert.Equal(due, listed.Items[0].DueAt);

        var foreign = await Assert.ThrowsAsync<McpException>(() => Reminders(UserB).CompleteAsync(created.Id, Ct));
        Assert.Equal(ErrorCodes.ReminderNotFound, foreign.Message);

        var completed = await Reminders(UserA).CompleteAsync(created.Id, Ct);
        Assert.Equal(_clock.GetUtcNow(), completed.CompletedAt);
        Assert.Empty((await Reminders(UserA).ListAsync(Ct)).Items);
    }

    [Fact]
    public async Task Reminder_in_the_past_is_a_tool_error_with_the_code()
    {
        var error = await Assert.ThrowsAsync<McpException>(() =>
            Reminders(UserA).CreateAsync("late", _clock.GetUtcNow().AddMinutes(-5), Ct));

        Assert.Equal(ErrorCodes.ReminderInPast, error.Message);
        Assert.Empty(await _db.AllAsync<Reminder>());
    }

    [Fact]
    public async Task A_tool_without_an_authenticated_user_refuses_to_run()
    {
        var anonymous = new NoteTools(new SaveNoteHandler(_db.New(), _clock), new SearchNotesHandler(_db.New()),
            new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() });

        await Assert.ThrowsAsync<InvalidOperationException>(() => anonymous.SearchAsync(null, Ct));
    }
}
