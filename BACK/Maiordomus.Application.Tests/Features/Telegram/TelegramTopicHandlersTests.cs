using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Telegram.DeleteTelegramTopics;
using Maiordomus.Application.Features.Telegram.GetTelegramTopics;
using Maiordomus.Application.Features.Telegram.SaveTelegramTopic;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>The topics the bot created in a user's chat: stored per user and key, only for the user's current chat.</summary>
public class TelegramTopicHandlersTests
{
    private const long AnaChat = 100;
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<SaveTelegramTopicResponse> Save(Guid user, long chat, string key, int thread, string? machine = null, string? tab = null) =>
        new SaveTelegramTopicHandler(_db.New(), _clock).ExecuteAsync(Ct, new SaveTelegramTopicRequest(user, chat, key, thread, "repo", machine, tab));

    private async Task<IReadOnlyList<TelegramTopicItem>> Topics(Guid user, long chat = AnaChat) =>
        (await new GetTelegramTopicsHandler(_db.New()).ExecuteAsync(Ct, new GetTelegramTopicsRequest(user, chat))).Topics;

    private Task LinkAsync() => _db.AddAsync(
        new TelegramLink { UserId = Ana, ChatId = AnaChat, LinkedAt = TestClock.DefaultStart },
        new TelegramLink { UserId = Bob, ChatId = 200, LinkedAt = TestClock.DefaultStart });

    [Fact]
    public async Task A_topic_is_stored_for_the_users_linked_chat()
    {
        await LinkAsync();

        var saved = await Save(Ana, AnaChat, "github.com/owner/repo", 7, "desk", "12-1");

        Assert.True(saved.Stored);
        var topic = Assert.Single(await Topics(Ana));
        Assert.Equal(new TelegramTopicItem("github.com/owner/repo", 7, "repo", "desk", "12-1"), topic);
        var row = Assert.Single(await _db.AllAsync<TelegramTopic>());
        Assert.Equal(AnaChat, row.ChatId);
        Assert.Equal(_clock.GetUtcNow(), row.CreatedAt);
    }

    [Fact]
    public async Task Saving_the_same_key_again_updates_the_topic()
    {
        await LinkAsync();
        await Save(Ana, AnaChat, "github.com/owner/repo", 7, "desk", "12-1");
        _clock.Advance(TimeSpan.FromMinutes(1));

        await Save(Ana, AnaChat, "github.com/owner/repo", 7, "laptop", "40-2");

        var row = Assert.Single(await _db.AllAsync<TelegramTopic>());
        Assert.Equal(("laptop", "40-2"), (row.Machine, row.TabId));
        Assert.Equal(TestClock.DefaultStart, row.CreatedAt);
        Assert.Equal(_clock.GetUtcNow(), row.UpdatedAt);
    }

    [Fact]
    public async Task Nothing_is_stored_for_a_chat_that_is_not_the_users_linked_one()
    {
        await LinkAsync();

        var saved = await Save(Ana, 200, "assistant", 3);

        Assert.False(saved.Stored);
        Assert.Empty(await _db.AllAsync<TelegramTopic>());
    }

    [Fact]
    public async Task Topics_of_another_chat_or_user_are_not_listed()
    {
        await LinkAsync();
        await Save(Ana, AnaChat, "assistant", 3);
        await Save(Bob, 200, "assistant", 4);

        Assert.Equal([3], (await Topics(Ana)).Select(t => t.ThreadId));
        Assert.Empty(await Topics(Ana, chat: 200));
    }

    [Fact]
    public async Task A_topic_of_an_old_chat_is_replaced_by_the_new_chats_one()
    {
        await _db.AddAsync(new TelegramLink { UserId = Ana, ChatId = 300, LinkedAt = TestClock.DefaultStart });
        await _db.AddAsync(new TelegramTopic { UserId = Ana, Key = "assistant", ChatId = AnaChat, ThreadId = 3, Title = "old" });

        await Save(Ana, 300, "assistant", 9);

        var row = Assert.Single(await _db.AllAsync<TelegramTopic>());
        Assert.Equal((300L, 9), (row.ChatId, row.ThreadId));
    }

    [Fact]
    public async Task A_key_is_stored_normalized_so_another_case_updates_the_same_topic()
    {
        await LinkAsync();
        await Save(Ana, AnaChat, "GitHub.com/Owner/Repo", 7);

        await Save(Ana, AnaChat, "github.com/owner/repo", 8);

        var row = Assert.Single(await _db.AllAsync<TelegramTopic>());
        Assert.Equal(("github.com/owner/repo", 8), (row.Key, row.ThreadId));
    }

    [Fact]
    public async Task Deleting_forgets_one_topic_only_while_it_points_at_the_same_thread()
    {
        await LinkAsync();
        await Save(Ana, AnaChat, "github.com/owner/repo", 7);
        await Save(Ana, AnaChat, "assistant", 3);
        await Save(Bob, 200, "github.com/owner/repo", 9);

        var stale = await Delete(new DeleteTelegramTopicsRequest(Ana, "GitHub.com/owner/repo", ThreadId: 6));
        var current = await Delete(new DeleteTelegramTopicsRequest(Ana, "GitHub.com/owner/repo", ThreadId: 7));

        Assert.Equal((0, 1), (stale.Deleted, current.Deleted));
        Assert.Equal([3], (await Topics(Ana)).Select(t => t.ThreadId));
        Assert.Single(await Topics(Bob, chat: 200));
    }

    [Fact]
    public async Task Deleting_without_a_key_forgets_all_of_the_users_topics_and_no_one_elses()
    {
        await LinkAsync();
        await Save(Ana, AnaChat, "github.com/owner/repo", 7);
        await Save(Ana, AnaChat, "assistant", 3);
        await Save(Bob, 200, "assistant", 9);

        var deleted = await Delete(new DeleteTelegramTopicsRequest(Ana));
        var again = await Delete(new DeleteTelegramTopicsRequest(Ana));

        Assert.Equal((2, 0), (deleted.Deleted, again.Deleted));
        Assert.Empty(await Topics(Ana));
        Assert.Single(await Topics(Bob, chat: 200));
    }

    private Task<DeleteTelegramTopicsResponse> Delete(DeleteTelegramTopicsRequest request) =>
        new DeleteTelegramTopicsHandler(_db.New()).ExecuteAsync(Ct, request);
}
