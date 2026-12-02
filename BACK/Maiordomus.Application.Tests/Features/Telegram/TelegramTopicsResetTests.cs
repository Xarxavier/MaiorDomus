using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>
/// Starting topics from zero (<c>/topics_reset</c>), stale topics healing themselves, and duplicates prevented by
/// normalized project keys.
/// </summary>
public class TelegramTopicsResetTests
{
    private const long AnaChat = 100;
    private const string Repo = "github.com/owner/repo";
    private static readonly Guid Ana = Guid.NewGuid();

    private static readonly MachinePresence Desk = new("desk", true, TestClock.DefaultStart, "0.3.0", true,
        [new BridgeTab("12-1", "api", BridgeTabState.Idle, true, true, null, "/srv/repo", Repo)]);

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeTelegramApi _telegram = new() { TopicsEnabled = true };
    private readonly FakeAgentRelay _relay = new();
    private readonly TelegramBackgroundWork _background = new();
    private readonly TelegramTopics _topics;
    private readonly TelegramWorkspace _workspace;

    public TelegramTopicsResetTests()
    {
        var scopes = Scopes(_db, _clock);
        _topics = new TelegramTopics(_telegram, new FakeBotInfo(), scopes, _clock, NullLogger<TelegramTopics>.Instance);
        _workspace = new TelegramWorkspace(_telegram, _relay, scopes, _clock, NullLogger<TelegramWorkspace>.Instance, _background, _topics);
        _relay.Machines[Ana] = [Desk];
        _relay.Online = true;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TelegramUpdateHandler Handler() =>
        new(
            new ResolveTelegramChatHandler(_db.New()),
            new LinkTelegramChatHandler(_db.New(), _clock),
            new ReceiveInboundMessageHandler(_db.New(), _clock),
            new ResetConversationHandler(_db.New(), _clock),
            _relay,
            _telegram,
            _workspace,
            TelegramUpdateHandlerTests.Terminal(_db, _clock, _telegram, _relay),
            Options.Create(new AppOptions()),
            NullLogger<TelegramUpdateHandler>.Instance,
            _topics);

    private Task LinkAsync() => _db.AddAsync(new TelegramLink { UserId = Ana, ChatId = AnaChat, LinkedAt = TestClock.DefaultStart });

    private Task Send(string? text, int? thread = null, bool service = false) =>
        Handler().HandleAsync(new TelegramIncomingMessage(AnaChat, 5, text, IsPrivateChat: true, thread, service), Ct);

    private Task Press(string data, int? thread = null) =>
        Handler().HandleCallbackAsync(new TelegramIncomingCallback("cb-1", AnaChat, data, IsPrivateChat: true, thread), Ct);

    /// <summary>Stores a topic; topics are listed by creation, so a lower thread was created earlier.</summary>
    private Task AddTopicAsync(string key, int thread) => _db.AddAsync(new TelegramTopic
    {
        UserId = Ana, Key = key, ChatId = AnaChat, ThreadId = thread, Title = "repo",
        CreatedAt = TestClock.DefaultStart.AddSeconds(thread), UpdatedAt = TestClock.DefaultStart,
    });

    /// <summary>Sends <c>/topics_reset</c> and returns the data of its confirm and cancel buttons.</summary>
    private async Task<(string Confirm, string Cancel)> AskResetAsync(int? thread = null)
    {
        await Send("/topics_reset", thread);
        var question = _telegram.WithKeyboard[^1];
        Assert.Equal(TelegramBotTexts.TopicsResetQuestion, question.Text);
        var buttons = question.Keyboard.Rows.Single();
        Assert.Equal([TelegramBotTexts.ResetConfirmLabel, TelegramBotTexts.ResetCancelLabel], buttons.Select(b => b.Text));
        return (buttons[0].Data, buttons[1].Data);
    }

    [Fact]
    public async Task Reset_asks_first_and_changes_nothing_until_confirmed()
    {
        await LinkAsync();
        await AddTopicAsync(Repo, 41);

        await AskResetAsync();

        Assert.Empty(_telegram.DeleteTopicCalls);
        Assert.Contains(await _db.AllAsync<TelegramTopic>(), t => t.ThreadId == 41);
    }

    [Fact]
    public async Task A_confirmed_reset_deletes_every_topic_forgets_them_and_creates_the_assistant_again()
    {
        await LinkAsync();
        await Send("hello");
        var oldAssistant = Assert.Single(_telegram.CreatedTopics).ThreadId;
        await AddTopicAsync(Repo, 41);
        await AddTopicAsync("local:0123456789abcdef", 42);
        await AddTopicAsync(WorkspaceProjects.RetiredPrefix + "100:43", 43);
        var (confirm, _) = await AskResetAsync(thread: 41);

        await Press(confirm, thread: 41);

        Assert.Equal(TelegramBotTexts.TopicsResetStarted, _telegram.Answers[^1].Text);
        Assert.Equal(new[] { oldAssistant, 41, 42, 43 }.Order(), _telegram.DeleteTopicCalls.Select(c => c.ThreadId).Order());
        var created = _telegram.CreatedTopics[^1];
        Assert.Equal(TelegramTopics.AssistantTitle, created.Name);
        Assert.NotEqual(oldAssistant, created.ThreadId);
        var row = Assert.Single(await _db.AllAsync<TelegramTopic>());
        Assert.Equal((WorkspaceProjects.AssistantKey, created.ThreadId), (row.Key, row.ThreadId));
        Assert.Equal((created.ThreadId, TelegramBotTexts.TopicsResetDone(4, 0, 0, assistantCreated: true)),
            (_telegram.InTopics[^1].ThreadId!.Value, _telegram.InTopics[^1].Text));
    }

    [Fact]
    public async Task Topics_already_gone_are_ignored_and_failures_are_forgotten_anyway()
    {
        await LinkAsync();
        await AddTopicAsync(WorkspaceProjects.AssistantKey, 40);
        await AddTopicAsync(Repo, 41);
        await AddTopicAsync("local:0123456789abcdef", 42);
        _telegram.GoneTopics.Add(41);
        var (confirm, _) = await AskResetAsync();
        _telegram.DeleteTopicFailures.Enqueue(new HttpRequestException("down"));

        await Press(confirm);

        var result = _telegram.InTopics[^1].Text;
        Assert.Equal(TelegramBotTexts.TopicsResetDone(deleted: 1, alreadyGone: 1, failed: 1, assistantCreated: true), result);
        Assert.Equal([WorkspaceProjects.AssistantKey], (await _db.AllAsync<TelegramTopic>()).Select(t => t.Key));
    }

    [Fact]
    public async Task Flood_control_is_waited_out_and_the_delete_retried()
    {
        await LinkAsync();
        await AddTopicAsync(Repo, 41);
        var clock = new RecordingClock();
        var topics = new TelegramTopics(_telegram, new FakeBotInfo(), Scopes(_db, clock), clock, NullLogger<TelegramTopics>.Instance);
        _telegram.DeleteTopicFailures.Enqueue(new TelegramRateLimitedException(TimeSpan.FromSeconds(3)));
        _telegram.DeleteTopicFailures.Enqueue(new TelegramRateLimitedException(TimeSpan.FromHours(1)));

        var result = await topics.ResetAsync(Ana, AnaChat, recreateAssistant: false, Ct);

        Assert.Equal([41, 41, 41], _telegram.DeleteTopicCalls.Select(c => c.ThreadId));
        Assert.Equal([TimeSpan.FromSeconds(3), TelegramTopics.MaxRetryAfter], clock.Waits);
        Assert.Equal((1, 0, 0), (result.Deleted, result.AlreadyGone, result.Failed));
        Assert.Null(result.Assistant);
        Assert.Empty(await _db.AllAsync<TelegramTopic>());
    }

    [Fact]
    public async Task Resetting_twice_leaves_one_fresh_assistant_topic()
    {
        await LinkAsync();
        await AddTopicAsync(Repo, 41);

        await _topics.ResetAsync(Ana, AnaChat, recreateAssistant: true, Ct);
        var second = await _topics.ResetAsync(Ana, AnaChat, recreateAssistant: true, Ct);

        Assert.Equal((1, 0, 0), (second.Deleted, second.AlreadyGone, second.Failed));
        var row = Assert.Single(await _db.AllAsync<TelegramTopic>());
        Assert.Equal((WorkspaceProjects.AssistantKey, _telegram.CreatedTopics[^1].ThreadId), (row.Key, row.ThreadId));
    }

    [Fact]
    public async Task Cancel_keeps_the_topics_and_its_confirmation_no_longer_works()
    {
        await LinkAsync();
        await AddTopicAsync(Repo, 41);
        var (confirm, cancel) = await AskResetAsync();

        await Press(cancel);
        await Press(confirm);

        Assert.Equal([TelegramBotTexts.TopicsResetCancelled, TelegramBotTexts.TopicsResetExpired], _telegram.Answers.Select(a => a.Text));
        Assert.Empty(_telegram.DeleteTopicCalls);
        Assert.Contains(await _db.AllAsync<TelegramTopic>(), t => t.ThreadId == 41);
    }

    [Fact]
    public async Task An_expired_or_replaced_confirmation_does_nothing()
    {
        await LinkAsync();
        await AddTopicAsync(Repo, 41);
        var (old, _) = await AskResetAsync();
        var (expiring, _) = await AskResetAsync();

        await Press(old);
        _clock.Advance(TelegramTopics.ResetConfirmationTime);
        await Press(expiring);

        Assert.Equal([TelegramBotTexts.TopicsResetExpired, TelegramBotTexts.TopicsResetExpired], _telegram.Answers.Select(a => a.Text));
        Assert.Empty(_telegram.DeleteTopicCalls);
    }

    [Fact]
    public async Task A_confirmation_works_once()
    {
        await LinkAsync();
        await AddTopicAsync(Repo, 41);
        var (confirm, _) = await AskResetAsync();

        await Press(confirm);
        var calls = _telegram.DeleteTopicCalls.Count;
        await Press(confirm);

        Assert.Equal(TelegramBotTexts.TopicsResetExpired, _telegram.Answers[^1].Text);
        Assert.Equal(calls, _telegram.DeleteTopicCalls.Count);
    }

    [Fact]
    public void The_reset_buttons_round_trip_and_forged_data_is_rejected()
    {
        Assert.Equal(new TelegramCallbackData(TelegramCallbackAction.ResetTopics, ActionKey: "0123456789ab"),
            TelegramCallbacks.Parse(TelegramCallbacks.ResetTopics("0123456789ab")));
        Assert.Equal(new TelegramCallbackData(TelegramCallbackAction.CancelResetTopics, ActionKey: "0123456789ab"),
            TelegramCallbacks.Parse(TelegramCallbacks.CancelResetTopics("0123456789ab")));
        Assert.Null(TelegramCallbacks.Parse("zr:not-a-key"));
    }

    [Fact]
    public async Task A_stale_topic_is_forgotten_even_when_it_cannot_be_created_again()
    {
        await LinkAsync();
        await AddTopicAsync(Repo, 41);
        _telegram.GoneTopics.Add(41);
        _telegram.CreateTopicFailure = new HttpRequestException("down");

        await _topics.SendAsync(Ana, AnaChat, Repo, "repo", "done", null, Ct);

        Assert.Empty(await _db.AllAsync<TelegramTopic>());
        Assert.Equal((null, "done"), (_telegram.InTopics[^1].ThreadId, _telegram.InTopics[^1].Text));

        _telegram.CreateTopicFailure = null;
        await _topics.SendAsync(Ana, AnaChat, Repo, "repo", "again", null, Ct);

        var created = _telegram.CreatedTopics[^1].ThreadId;
        Assert.Equal(created, Assert.Single(await _db.AllAsync<TelegramTopic>()).ThreadId);
        Assert.Equal((created, "again"), (_telegram.InTopics[^1].ThreadId!.Value, _telegram.InTopics[^1].Text));
    }

    [Fact]
    public async Task A_stale_topic_is_replaced_and_keeps_its_chosen_pc()
    {
        await LinkAsync();
        await _db.AddAsync(new TelegramTopic
        {
            UserId = Ana, Key = Repo, ChatId = AnaChat, ThreadId = 41, Title = "repo", Machine = "desk", TabId = "12-1",
            CreatedAt = TestClock.DefaultStart, UpdatedAt = TestClock.DefaultStart,
        });
        _telegram.GoneTopics.Add(41);

        await _topics.SendAsync(Ana, AnaChat, Repo, "repo", "done", null, Ct);

        var row = Assert.Single(await _db.AllAsync<TelegramTopic>());
        Assert.Equal((_telegram.CreatedTopics[^1].ThreadId, "desk", "12-1"), (row.ThreadId, row.Machine, row.TabId));
        Assert.Equal((row.ThreadId, "done"), (_telegram.InTopics[^1].ThreadId!.Value, _telegram.InTopics[^1].Text));
    }

    [Fact]
    public async Task A_project_key_in_another_case_or_an_old_remote_form_finds_the_same_topic()
    {
        await LinkAsync();
        await AddTopicAsync("dev.azure.com/org/proj/_git/repo", 41);

        await _topics.SendAsync(Ana, AnaChat, "ssh.dev.azure.com/v3/Org/Proj/Repo", "Repo", "one", null, Ct);
        await _topics.SendAsync(Ana, AnaChat, " ORG.visualstudio.com/DefaultCollection/proj/_git/repo ", "Repo", "two", null, Ct);

        Assert.Empty(_telegram.CreatedTopics);
        Assert.Equal([(41, "one"), (41, "two")], _telegram.InTopics.Select(m => (m.ThreadId!.Value, m.Text)));
    }

    [Fact]
    public async Task Text_in_a_retired_duplicate_topic_reaches_nothing_and_points_to_the_reset()
    {
        await LinkAsync();
        await AddTopicAsync(WorkspaceProjects.RetiredPrefix + "100:43", 43);

        await Send("hello", thread: 43);

        Assert.Empty(_relay.Queued);
        Assert.Empty(_relay.Commands);
        Assert.Equal((43, TelegramBotTexts.RetiredTopic), (_telegram.InTopics[^1].ThreadId, _telegram.InTopics[^1].Text));
    }

    [Fact]
    public async Task Service_messages_get_no_reply_and_other_non_text_messages_get_one()
    {
        await LinkAsync();
        await Send("hello");
        var before = _telegram.Sent.Count;

        await Send(null, thread: _telegram.CreatedTopics[0].ThreadId, service: true);
        Assert.Equal(before, _telegram.Sent.Count);

        await Send(null, thread: _telegram.CreatedTopics[0].ThreadId);
        Assert.Equal(TelegramBotTexts.OnlyText, Assert.Single(_telegram.Sent.Skip(before)).Text);
    }

    [Fact]
    public void Only_messages_people_send_count_as_content()
    {
        Assert.True(TelegramIncomingMessage.IsContent(global::Telegram.Bot.Types.Enums.MessageType.Voice));
        Assert.True(TelegramIncomingMessage.IsContent(global::Telegram.Bot.Types.Enums.MessageType.Text));
        Assert.False(TelegramIncomingMessage.IsContent(global::Telegram.Bot.Types.Enums.MessageType.ForumTopicCreated));
        Assert.False(TelegramIncomingMessage.IsContent(global::Telegram.Bot.Types.Enums.MessageType.PinnedMessage));
    }

    /// <summary>A clock whose timers fire at once and remember how long they were set for.</summary>
    private sealed class RecordingClock : TimeProvider
    {
        public List<TimeSpan> Waits { get; } = [];

        public override DateTimeOffset GetUtcNow() => TestClock.DefaultStart;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (Waits)
            {
                Waits.Add(dueTime);
            }

            return System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }
}
