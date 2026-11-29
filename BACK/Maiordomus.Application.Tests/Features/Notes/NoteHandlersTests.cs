using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Notes.DeleteNote;
using Maiordomus.Application.Features.Notes.SaveNote;
using Maiordomus.Application.Features.Notes.SearchNotes;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Notes;

public class NoteHandlersTests
{
    private static readonly Guid UserA = Guid.NewGuid();
    private static readonly Guid UserB = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<SaveNoteResponse> Save(Guid user, string? title, string? content, Guid? id = null) =>
        new SaveNoteHandler(_db.New(), _clock).ExecuteAsync(Ct, new SaveNoteRequest(user, id, title, content));

    private Task<SearchNotesResponse> Search(Guid user, string? query) =>
        new SearchNotesHandler(_db.New()).ExecuteAsync(Ct, new SearchNotesRequest(user, query));

    private Task<DeleteNoteResponse> Delete(Guid user, Guid id) =>
        new DeleteNoteHandler(_db.New()).ExecuteAsync(Ct, new DeleteNoteRequest(user, id));

    [Fact]
    public async Task Saves_a_new_note_trimmed()
    {
        var result = await Save(UserA, "  Groceries ", " milk, eggs ");

        Assert.True(result.Created);
        Assert.Equal("Groceries", result.Title);
        Assert.Equal("milk, eggs", result.Content);
        var stored = Assert.Single(await _db.AllAsync<Note>());
        Assert.Equal(result.Id, stored.Id);
        Assert.Equal(UserA, stored.UserId);
        Assert.Equal("Groceries", stored.Title);
        Assert.Equal("milk, eggs", stored.Content);
        Assert.Equal(_clock.GetUtcNow(), stored.CreatedAt);
        Assert.Equal(_clock.GetUtcNow(), stored.UpdatedAt);
    }

    [Fact]
    public async Task Saving_with_an_id_updates_the_note_in_place()
    {
        var created = await Save(UserA, "Groceries", "milk");
        var createdAt = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromHours(1));

        var updated = await Save(UserA, "Groceries", "milk, bread", created.Id);

        Assert.False(updated.Created);
        Assert.Equal(created.Id, updated.Id);
        var stored = Assert.Single(await _db.AllAsync<Note>());
        Assert.Equal("milk, bread", stored.Content);
        Assert.Equal(createdAt, stored.CreatedAt);
        Assert.Equal(_clock.GetUtcNow(), stored.UpdatedAt);
    }

    [Fact]
    public async Task Another_users_note_cannot_be_updated()
    {
        var created = await Save(UserA, "Groceries", "milk");

        var error = await Assert.ThrowsAsync<NotFoundException>(() => Save(UserB, "Mine", "now", created.Id));

        Assert.Equal(ErrorCodes.NoteNotFound, error.Code);
        Assert.Equal("milk", Assert.Single(await _db.AllAsync<Note>()).Content);
    }

    public static TheoryData<string?, string?, string> BadNotes => new()
    {
        { null, "content", ErrorCodes.NoteTitleRequired },
        { "  ", "content", ErrorCodes.NoteTitleRequired },
        { new string('t', SaveNoteHandler.MaxTitleLength + 1), "content", ErrorCodes.NoteTitleTooLong },
        { "title", null, ErrorCodes.NoteContentRequired },
        { "title", "   ", ErrorCodes.NoteContentRequired },
        { "title", new string('c', SaveNoteHandler.MaxContentLength + 1), ErrorCodes.NoteContentTooLong }
    };

    [Theory]
    [MemberData(nameof(BadNotes))]
    public async Task Refuses_an_invalid_note(string? title, string? content, string code)
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => Save(UserA, title, content));

        Assert.Equal(code, error.Code);
        Assert.Empty(await _db.AllAsync<Note>());
    }

    [Fact]
    public async Task Search_matches_title_or_content_ignoring_case_newest_first_and_only_the_callers()
    {
        var older = await Save(UserA, "Shopping LIST", "milk");
        _clock.Advance(TimeSpan.FromMinutes(1));
        var newer = await Save(UserA, "Ideas", "a shopping app");
        await Save(UserA, "Unrelated", "nothing here");
        await Save(UserB, "Shopping", "not yours");

        var result = await Search(UserA, "  SHOPPING ");

        Assert.Equal([newer.Id, older.Id], result.Items.Select(i => i.Id));
        Assert.Equal("Ideas", result.Items[0].Title);
        Assert.Equal("a shopping app", result.Items[0].Preview);
        Assert.False(result.Items[0].Truncated);
        Assert.Equal(_clock.GetUtcNow(), result.Items[0].UpdatedAt);
    }

    [Fact]
    public async Task Search_returns_at_most_twenty_previews()
    {
        for (var i = 0; i < SearchNotesHandler.MaxResults + 5; i++)
        {
            await Save(UserA, $"Note {i}", new string('x', SearchNotesHandler.PreviewLength + 10));
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        var result = await Search(UserA, null);

        Assert.Equal(SearchNotesHandler.MaxResults, result.Items.Count);
        Assert.Equal("Note 24", result.Items[0].Title);
        Assert.All(result.Items, i =>
        {
            Assert.Equal(SearchNotesHandler.PreviewLength, i.Preview.Length);
            Assert.True(i.Truncated);
        });
    }

    [Fact]
    public async Task Deletes_only_the_callers_note()
    {
        var mine = await Save(UserA, "Mine", "text");
        var theirs = await Save(UserB, "Theirs", "text");

        await Delete(UserA, mine.Id);
        var error = await Assert.ThrowsAsync<NotFoundException>(() => Delete(UserA, theirs.Id));

        Assert.Equal(ErrorCodes.NoteNotFound, error.Code);
        Assert.Equal(theirs.Id, Assert.Single(await _db.AllAsync<Note>()).Id);
    }
}
