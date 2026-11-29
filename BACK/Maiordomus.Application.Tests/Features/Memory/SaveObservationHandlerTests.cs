using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Memory;
using Maiordomus.Application.Features.Memory.SaveObservation;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Memory;

public class SaveObservationHandlerTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<SaveObservationResponse> Save(Guid user, string? type, string? title, string? content, string? topicKey = null) =>
        new SaveObservationHandler(_db.New(), _clock).ExecuteAsync(Ct, new SaveObservationRequest(user, type, title, content, topicKey));

    [Fact]
    public async Task A_new_memory_is_inserted_with_its_counters_hash_and_review_date()
    {
        var saved = await Save(Ana, "Preference", "Coffee", "Takes coffee   WITHOUT sugar");

        Assert.Equal(SaveObservationAction.Created, saved.Action);
        Assert.Equal(1, saved.RevisionCount);
        Assert.Equal(1, saved.DuplicateCount);
        Assert.False(saved.Truncated);
        var row = Assert.Single(await _db.AllAsync<Observation>());
        Assert.Equal(saved.Id, row.Id);
        Assert.Equal(Ana, row.UserId);
        Assert.Equal("preference", row.Type);
        Assert.Equal("Coffee", row.Title);
        Assert.Equal("Takes coffee   WITHOUT sugar", row.Content);
        Assert.Null(row.TopicKey);
        Assert.Equal(MemoryText.NormalizedHash("takes coffee without sugar"), row.NormalizedHash);
        Assert.Equal(_clock.GetUtcNow(), row.CreatedAt);
        Assert.Equal(_clock.GetUtcNow(), row.UpdatedAt);
        Assert.Equal(_clock.GetUtcNow(), row.LastSeenAt);
        Assert.Equal(_clock.GetUtcNow().AddMonths(3), row.ReviewAfter);
        Assert.False(row.Pinned);
        Assert.Null(row.DeletedAt);
        Assert.Empty(await _db.AllAsync<ObservationVersion>());
    }

    [Theory]
    [InlineData("preference", 3)]
    [InlineData("finance", 3)]
    [InlineData("fact", 12)]
    [InlineData("person", 12)]
    [InlineData("decision", 6)]
    [InlineData("task", 6)]
    [InlineData("learning", 6)]
    [InlineData("other", 6)]
    public async Task Review_after_depends_on_the_type(string type, int months)
    {
        await Save(Ana, type, "t", "c");

        Assert.Equal(_clock.GetUtcNow().AddMonths(months), Assert.Single(await _db.AllAsync<Observation>()).ReviewAfter);
    }

    [Fact]
    public async Task Private_blocks_are_redacted_in_any_case_and_across_lines_before_hashing()
    {
        await Save(Ana, "fact", "Bank <PRIVATE>1234</PRIVATE>", "Card pin <private>\n12\n34</private> and code <Private>x</pRivate> end");

        var row = Assert.Single(await _db.AllAsync<Observation>());
        Assert.Equal("Bank [REDACTED]", row.Title);
        Assert.Equal("Card pin [REDACTED] and code [REDACTED] end", row.Content);
        Assert.Equal(MemoryText.NormalizedHash("Card pin [REDACTED] and code [REDACTED] end"), row.NormalizedHash);
    }

    [Fact]
    public async Task Saving_a_live_topic_key_updates_it_and_snapshots_the_previous_version()
    {
        var first = await Save(Ana, "finance", "Budget", "Groceries 300", "finance/budget");
        _clock.Advance(TimeSpan.FromHours(1));

        var second = await Save(Ana, "decision", "Budget v2", "Groceries 350", " Finance/Budget ");

        Assert.Equal(SaveObservationAction.Updated, second.Action);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, second.RevisionCount);
        var row = Assert.Single(await _db.AllAsync<Observation>());
        Assert.Equal("decision", row.Type);
        Assert.Equal("Budget v2", row.Title);
        Assert.Equal("Groceries 350", row.Content);
        Assert.Equal("finance/budget", row.TopicKey);
        Assert.Equal(MemoryText.NormalizedHash("Groceries 350"), row.NormalizedHash);
        Assert.Equal(2, row.RevisionCount);
        Assert.Equal(TestClock.DefaultStart, row.CreatedAt);
        Assert.Equal(_clock.GetUtcNow(), row.UpdatedAt);
        Assert.Equal(_clock.GetUtcNow(), row.LastSeenAt);
        Assert.Equal(_clock.GetUtcNow().AddMonths(6), row.ReviewAfter);
        var version = Assert.Single(await _db.AllAsync<ObservationVersion>());
        Assert.Equal(first.Id, version.ObservationId);
        Assert.Equal(1, version.Version);
        Assert.Equal("Budget", version.Title);
        Assert.Equal("Groceries 300", version.Content);
        Assert.Equal(_clock.GetUtcNow(), version.CreatedAt);
    }

    [Fact]
    public async Task Each_upsert_adds_the_next_version_number()
    {
        await Save(Ana, "fact", "a", "one", "k");
        await Save(Ana, "fact", "a", "two", "k");
        var third = await Save(Ana, "fact", "a", "three", "k");

        Assert.Equal(3, third.RevisionCount);
        Assert.Equal(["one", "two"], (await _db.AllAsync<ObservationVersion>()).OrderBy(v => v.Version).Select(v => v.Content));
        Assert.Equal([1, 2], (await _db.AllAsync<ObservationVersion>()).OrderBy(v => v.Version).Select(v => v.Version));
    }

    [Fact]
    public async Task A_deleted_topic_key_is_not_upserted_a_new_row_is_created()
    {
        var first = await Save(Ana, "fact", "a", "one", "k");
        await using (var db = _db.New())
        {
            var row = db.Set<Observation>().Single();
            row.DeletedAt = _clock.GetUtcNow();
            db.Update(row);
            await db.SaveChangesAsync(Ct);
        }

        var second = await Save(Ana, "fact", "a", "two", "k");

        Assert.Equal(SaveObservationAction.Created, second.Action);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(2, (await _db.AllAsync<Observation>()).Count);
    }

    [Fact]
    public async Task The_same_content_type_and_title_within_15_minutes_is_a_duplicate()
    {
        var first = await Save(Ana, "fact", "Dog", "The dog is called Rex");
        _clock.Advance(TimeSpan.FromMinutes(14));

        var again = await Save(Ana, "fact", "Dog", "  the DOG is   called rex ");

        Assert.Equal(SaveObservationAction.Deduplicated, again.Action);
        Assert.Equal(first.Id, again.Id);
        Assert.Equal(2, again.DuplicateCount);
        var row = Assert.Single(await _db.AllAsync<Observation>());
        Assert.Equal(2, row.DuplicateCount);
        Assert.Equal(1, row.RevisionCount);
        Assert.Equal(_clock.GetUtcNow(), row.LastSeenAt);
        Assert.Equal(TestClock.DefaultStart, row.UpdatedAt);
        Assert.Equal("The dog is called Rex", row.Content);
    }

    [Fact]
    public async Task The_same_content_after_15_minutes_is_a_new_row()
    {
        await Save(Ana, "fact", "Dog", "The dog is called Rex");
        _clock.Advance(TimeSpan.FromMinutes(16));

        var again = await Save(Ana, "fact", "Dog", "The dog is called Rex");

        Assert.Equal(SaveObservationAction.Created, again.Action);
        Assert.Equal(2, (await _db.AllAsync<Observation>()).Count);
    }

    [Theory]
    [InlineData("learning", "Dog")]
    [InlineData("fact", "Pet")]
    public async Task The_same_content_with_another_type_or_title_is_not_a_duplicate(string type, string title)
    {
        await Save(Ana, "fact", "Dog", "The dog is called Rex");

        var again = await Save(Ana, type, title, "The dog is called Rex");

        Assert.Equal(SaveObservationAction.Created, again.Action);
        Assert.Equal(2, (await _db.AllAsync<Observation>()).Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("opinion")]
    public async Task An_unknown_type_is_rejected(string? type)
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => Save(Ana, type, "t", "c"));

        Assert.Equal(ErrorCodes.MemoryInvalidType, error.Code);
        Assert.Empty(await _db.AllAsync<Observation>());
    }

    [Fact]
    public async Task A_missing_title_or_content_is_rejected()
    {
        Assert.Equal(ErrorCodes.MemoryTitleRequired, (await Assert.ThrowsAsync<BusinessException>(() => Save(Ana, "fact", " ", "c"))).Code);
        Assert.Equal(ErrorCodes.MemoryContentRequired, (await Assert.ThrowsAsync<BusinessException>(() => Save(Ana, "fact", "t", null))).Code);
        Assert.Equal(ErrorCodes.MemoryTitleTooLong, (await Assert.ThrowsAsync<BusinessException>(() => Save(Ana, "fact", new string('t', 201), "c"))).Code);
        Assert.Equal(ErrorCodes.MemoryTopicKeyTooLong, (await Assert.ThrowsAsync<BusinessException>(() => Save(Ana, "fact", "t", "c", new string('k', 201)))).Code);
        Assert.Empty(await _db.AllAsync<Observation>());
    }

    [Fact]
    public async Task Content_over_50000_characters_is_cut_and_reported()
    {
        var saved = await Save(Ana, "other", "Long", new string('x', 50_010));

        Assert.True(saved.Truncated);
        Assert.Equal(50_000, Assert.Single(await _db.AllAsync<Observation>()).Content.Length);
    }

    [Fact]
    public async Task Content_of_exactly_50000_characters_is_kept_whole()
    {
        var saved = await Save(Ana, "other", "Long", new string('x', 50_000));

        Assert.False(saved.Truncated);
        Assert.Equal(50_000, Assert.Single(await _db.AllAsync<Observation>()).Content.Length);
    }

    [Fact]
    public async Task Topic_keys_and_duplicates_never_cross_users()
    {
        var anaTopic = await Save(Ana, "fact", "Dog", "Rex", "pets/dog");
        var anaPlain = await Save(Ana, "fact", "Cat", "Tom");
        var bobTopic = await Save(Bob, "fact", "Dog", "Rex", "pets/dog");
        var bobPlain = await Save(Bob, "fact", "Cat", "Tom");

        Assert.Equal(SaveObservationAction.Created, bobTopic.Action);
        Assert.Equal(SaveObservationAction.Created, bobPlain.Action);
        Assert.NotEqual(anaTopic.Id, bobTopic.Id);
        Assert.NotEqual(anaPlain.Id, bobPlain.Id);
        var rows = await _db.AllAsync<Observation>();
        Assert.Equal(2, rows.Count(r => r.UserId == Ana));
        Assert.Equal(2, rows.Count(r => r.UserId == Bob));
        Assert.All(rows, r => Assert.Equal(1, r.RevisionCount));
        Assert.All(rows, r => Assert.Equal(1, r.DuplicateCount));
        Assert.Empty(await _db.AllAsync<ObservationVersion>());
    }
}
