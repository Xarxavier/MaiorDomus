using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Memory;
using Maiordomus.Application.Features.Memory.DeleteObservation;
using Maiordomus.Application.Features.Memory.GetContext;
using Maiordomus.Application.Features.Memory.GetObservation;
using Maiordomus.Application.Features.Memory.PinObservation;
using Maiordomus.Application.Features.Memory.SaveObservation;
using Maiordomus.Application.Features.Memory.SearchObservations;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Search;

namespace Maiordomus.Application.Tests.Features.Memory;

public class MemoryReadHandlersTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<SaveObservationResponse> Save(Guid user, string title, string content, string type = "fact", string? topicKey = null) =>
        new SaveObservationHandler(_db.New(), _clock).ExecuteAsync(Ct, new SaveObservationRequest(user, type, title, content, topicKey));

    private Task<SearchObservationsResponse> Search(Guid user, string? query, string? type = null, int? limit = null) =>
        new SearchObservationsHandler(new InMemoryObservationSearch(_db.New()), _clock).ExecuteAsync(Ct, new SearchObservationsRequest(user, query, type, limit));

    private Task<GetObservationResponse> Get(Guid user, Guid id, bool history = false) =>
        new GetObservationHandler(_db.New()).ExecuteAsync(Ct, new GetObservationRequest(user, id, history));

    private Task<GetContextResponse> Context(Guid user, int? limit = null) =>
        new GetContextHandler(_db.New()).ExecuteAsync(Ct, new GetContextRequest(user, limit));

    private Task<DeleteObservationResponse> Delete(Guid user, Guid id) =>
        new DeleteObservationHandler(_db.New(), _clock).ExecuteAsync(Ct, new DeleteObservationRequest(user, id));

    private Task<PinObservationResponse> Pin(Guid user, Guid id, bool pinned = true) =>
        new PinObservationHandler(_db.New()).ExecuteAsync(Ct, new PinObservationRequest(user, id, pinned));

    [Fact]
    public async Task Search_ranks_title_matches_above_content_matches_and_returns_previews()
    {
        var inContent = await Save(Ana, "Shopping", "Buy oat milk " + new string('x', 400));
        _clock.Advance(TimeSpan.FromMinutes(1));
        var inTitle = await Save(Ana, "Milk brand", "Prefers the blue carton");
        await Save(Ana, "Car", "Service in March");

        var result = await Search(Ana, "MILK");

        Assert.Equal([inTitle.Id, inContent.Id], result.Items.Select(i => i.Id));
        var preview = result.Items[1].Preview;
        Assert.Equal(300, preview.Length);
        Assert.StartsWith("Buy oat milk", preview);
        Assert.EndsWith("…", preview);
        Assert.Equal("Prefers the blue carton", result.Items[0].Preview);
        Assert.Equal("Milk brand", result.Items[0].Title);
        Assert.Equal("fact", result.Items[0].Type);
    }

    [Fact]
    public async Task Search_ignores_accents_and_matches_short_terms()
    {
        var accented = await Save(Ana, "Café", "Cortado por la mañana");
        var shortTerm = await Save(Ana, "Plan", "Go to the TV shop");

        Assert.Equal([accented.Id], (await Search(Ana, "cafe manana")).Items.Select(i => i.Id));
        Assert.Equal([shortTerm.Id], (await Search(Ana, "tv")).Items.Select(i => i.Id));
    }

    [Fact]
    public async Task Search_boosts_pinned_memories_on_equal_text_score()
    {
        var first = await Save(Ana, "Gym", "Monday");
        var second = await Save(Ana, "Gym", "Tuesday");
        await Pin(Ana, first.Id);

        Assert.Equal([first.Id, second.Id], (await Search(Ana, "gym")).Items.Select(i => i.Id));
    }

    [Fact]
    public async Task Search_filters_by_type_and_clamps_the_limit_to_20()
    {
        for (var i = 0; i < 25; i++)
        {
            await Save(Ana, $"Note {i}", $"plant number {i}", "task");
        }
        var learning = await Save(Ana, "Plant care", "Water weekly", "learning");

        Assert.Equal(20, (await Search(Ana, "plant", limit: 500)).Items.Count);
        Assert.Equal(10, (await Search(Ana, "plant")).Items.Count);
        Assert.Single((await Search(Ana, "plant", limit: 0)).Items);
        Assert.Equal([learning.Id], (await Search(Ana, "plant", type: "Learning")).Items.Select(i => i.Id));
        Assert.Equal(ErrorCodes.MemoryInvalidType, (await Assert.ThrowsAsync<BusinessException>(() => Search(Ana, "plant", type: "nope"))).Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("?!")]
    public async Task Search_without_terms_is_rejected(string? query)
    {
        Assert.Equal(ErrorCodes.MemoryQueryRequired, (await Assert.ThrowsAsync<BusinessException>(() => Search(Ana, query))).Code);
    }

    [Fact]
    public async Task Search_skips_deleted_memories_and_other_users()
    {
        var deleted = await Save(Ana, "Wifi", "Router in the hall");
        await Delete(Ana, deleted.Id);
        var bobs = await Save(Bob, "Wifi", "Router upstairs");

        Assert.Empty((await Search(Ana, "wifi")).Items);
        Assert.Equal([bobs.Id], (await Search(Bob, "wifi")).Items.Select(i => i.Id));
    }

    [Fact]
    public async Task Get_returns_the_full_memory_and_its_history_on_request()
    {
        var first = await Save(Ana, "Budget", "300", "finance", "finance/budget");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Save(Ana, "Budget", "350", "finance", "finance/budget");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Save(Ana, "Budget", "400", "finance", "finance/budget");

        var plain = await Get(Ana, first.Id);
        var withHistory = await Get(Ana, first.Id, history: true);

        Assert.Equal("400", plain.Content);
        Assert.Equal("finance/budget", plain.TopicKey);
        Assert.Equal(3, plain.RevisionCount);
        Assert.Equal(1, plain.DuplicateCount);
        Assert.Equal(TestClock.DefaultStart, plain.CreatedAt);
        Assert.Equal(_clock.GetUtcNow(), plain.UpdatedAt);
        Assert.Equal(_clock.GetUtcNow().AddMonths(3), plain.ReviewAfter);
        Assert.Empty(plain.History);
        Assert.Equal([2, 1], withHistory.History.Select(h => h.Version));
        Assert.Equal(["350", "300"], withHistory.History.Select(h => h.Content));
    }

    [Fact]
    public async Task Another_users_or_a_deleted_memory_is_not_found()
    {
        var anas = await Save(Ana, "Secret", "Only mine");

        Assert.Equal(ErrorCodes.MemoryNotFound, (await Assert.ThrowsAsync<NotFoundException>(() => Get(Bob, anas.Id))).Code);
        Assert.Equal(ErrorCodes.MemoryNotFound, (await Assert.ThrowsAsync<NotFoundException>(() => Delete(Bob, anas.Id))).Code);
        Assert.Equal(ErrorCodes.MemoryNotFound, (await Assert.ThrowsAsync<NotFoundException>(() => Pin(Bob, anas.Id))).Code);
        Assert.Null(Assert.Single(await _db.AllAsync<Observation>()).DeletedAt);
        Assert.False(Assert.Single(await _db.AllAsync<Observation>()).Pinned);

        await Delete(Ana, anas.Id);

        Assert.Equal(ErrorCodes.MemoryNotFound, (await Assert.ThrowsAsync<NotFoundException>(() => Get(Ana, anas.Id))).Code);
        Assert.Equal(ErrorCodes.MemoryNotFound, (await Assert.ThrowsAsync<NotFoundException>(() => Delete(Ana, anas.Id))).Code);
    }

    [Fact]
    public async Task Delete_is_soft()
    {
        var saved = await Save(Ana, "Old", "Gone soon");
        _clock.Advance(TimeSpan.FromMinutes(5));

        await Delete(Ana, saved.Id);

        var row = Assert.Single(await _db.AllAsync<Observation>());
        Assert.Equal(_clock.GetUtcNow(), row.DeletedAt);
        Assert.Equal("Gone soon", row.Content);
    }

    [Fact]
    public async Task Pin_and_unpin_are_stored()
    {
        var saved = await Save(Ana, "Allergy", "Penicillin");

        var pinned = await Pin(Ana, saved.Id);
        Assert.True(pinned.Pinned);
        Assert.True(Assert.Single(await _db.AllAsync<Observation>()).Pinned);

        var unpinned = await Pin(Ana, saved.Id, pinned: false);
        Assert.False(unpinned.Pinned);
        Assert.False(Assert.Single(await _db.AllAsync<Observation>()).Pinned);
    }

    [Fact]
    public async Task Context_lists_pinned_first_then_most_recent_for_the_caller_only()
    {
        var oldPinned = await Save(Ana, "Allergy", "Penicillin");
        _clock.Advance(TimeSpan.FromMinutes(1));
        var older = await Save(Ana, "Older", "a");
        _clock.Advance(TimeSpan.FromMinutes(1));
        var newer = await Save(Ana, "Newer", "b");
        var deleted = await Save(Ana, "Deleted", "c");
        await Delete(Ana, deleted.Id);
        await Pin(Ana, oldPinned.Id);
        await Save(Bob, "Bob", "not for ana");

        var context = await Context(Ana);

        Assert.Equal([oldPinned.Id, newer.Id, older.Id], context.Items.Select(i => i.Id));
        Assert.True(context.Items[0].Pinned);
        Assert.False(context.HasMore);
    }

    [Fact]
    public async Task Context_stays_within_its_item_and_character_budget()
    {
        for (var i = 0; i < 30; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            await Save(Ana, $"Memory {i}", new string('z', 1000) + i);
        }

        var context = await Context(Ana);
        var small = await Context(Ana, limit: 3);

        Assert.True(context.HasMore);
        Assert.InRange(context.Items.Count, 1, 20);
        Assert.True(context.Items.Sum(i => i.Preview.Length + i.Title.Length) <= GetContextHandler.CharacterBudget);
        Assert.All(context.Items, i => Assert.True(i.Preview.Length <= MemoryText.PreviewLength));
        Assert.Equal("Memory 29", context.Items[0].Title);
        Assert.Equal(3, small.Items.Count);
        Assert.True(small.HasMore);
    }
}
