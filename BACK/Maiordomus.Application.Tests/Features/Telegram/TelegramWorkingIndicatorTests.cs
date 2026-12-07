using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Telegram.SaveTelegramTopic;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>While the agent works on a prompt the chat shows Telegram's "Thinking…" draft, and nothing once it is done.</summary>
public class TelegramWorkingIndicatorTests
{
    private const long AnaChat = 100;
    private static readonly Guid Ana = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly FakeTimeProvider _time = new(TestClock.DefaultStart);
    private readonly FakeTelegramApi _telegram = new();
    private readonly TelegramBackgroundWork _background = new();
    private readonly IServiceScopeFactory _scopes;
    private readonly TelegramWorkingIndicator _indicator;

    public TelegramWorkingIndicatorTests()
    {
        _scopes = Scopes(_db, _time);
        var topics = new TelegramTopics(_telegram, new FakeBotInfo(), _scopes, _time, NullLogger<TelegramTopics>.Instance);
        _indicator = new TelegramWorkingIndicator(_telegram, _scopes, _time, _background, NullLogger<TelegramWorkingIndicator>.Instance, topics);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> PromptAsync(ConversationMessageStatus status = ConversationMessageStatus.Delivered)
    {
        var message = new ConversationMessage
        {
            Id = Guid.NewGuid(), ConversationId = Guid.NewGuid(), UserId = Ana, Direction = ConversationMessageDirection.Inbound,
            Text = "hi", Status = status, CreatedAt = _time.GetUtcNow(), DeliveredAt = _time.GetUtcNow(),
        };
        await _db.AddAsync(message);
        return message.Id;
    }

    private async Task SetStatusAsync(Guid prompt, ConversationMessageStatus status)
    {
        await using var db = _db.New();
        (await db.Set<ConversationMessage>().AsTracking().SingleAsync(m => m.Id == prompt, Ct)).Status = status;
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Waits (without moving the clock) for a draft or typing call that is due now.</summary>
    private async Task<bool> CallAsync() => await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromSeconds(5), Ct);

    /// <summary>Waits for the next draft or typing call, moving the clock a step (default 1 s) at a time so the loop's delay can fire.</summary>
    private async Task<bool> NextCallAsync(TimeSpan within, TimeSpan? step = null)
    {
        var by = step ?? TimeSpan.FromSeconds(1);
        for (var waited = TimeSpan.Zero; waited <= within; waited += by)
        {
            if (await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromMilliseconds(50), Ct))
            {
                return true;
            }

            _time.Advance(by);
        }

        return false;
    }

    private Task IdleAsync() => _background.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);

    [Fact]
    public async Task A_prompt_in_flight_shows_the_thinking_draft_at_once_in_the_chat()
    {
        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt);

        Assert.True(await CallAsync());
        var draft = Assert.Single(_telegram.Drafts);
        Assert.Equal(AnaChat, draft.ChatId);
        Assert.Null(draft.ThreadId);
        Assert.NotEqual(0, draft.DraftId);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task The_draft_is_refreshed_before_it_expires_with_the_same_id()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());

        Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh));

        Assert.Equal(2, _telegram.Drafts.Count);
        Assert.Equal(_telegram.Drafts[0].DraftId, _telegram.Drafts[1].DraftId);
        Assert.True(_time.GetUtcNow() - TestClock.DefaultStart < TimeSpan.FromSeconds(30), "refreshed before the 30 s a draft lives");
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Once_the_prompt_is_no_longer_in_flight_nothing_more_is_sent()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());

        await SetStatusAsync(prompt, ConversationMessageStatus.Answered);
        Assert.False(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh * 2));
        await IdleAsync();

        Assert.Single(_telegram.Drafts);
    }

    [Fact]
    public async Task A_prompt_not_in_flight_shows_nothing()
    {
        var prompt = await PromptAsync(ConversationMessageStatus.Pending);

        _indicator.Start(Ana, AnaChat, prompt);
        await IdleAsync();

        Assert.Empty(_telegram.Drafts);
        Assert.Empty(_telegram.Typing);
    }

    [Fact]
    public async Task Stop_ends_the_indicator_at_once_and_nothing_follows()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());

        await _indicator.StopAsync(AnaChat);
        await IdleAsync();
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.False(await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromMilliseconds(100), Ct));
        Assert.Single(_telegram.Drafts);
    }

    [Fact]
    public async Task Stop_without_an_indicator_does_nothing()
    {
        await _indicator.StopAsync(AnaChat);

        Assert.Empty(_telegram.Drafts);
    }

    [Fact]
    public async Task When_drafts_fail_it_falls_back_to_typing_refreshed_every_few_seconds()
    {
        _telegram.DraftFailure = new InvalidOperationException("drafts not allowed here");
        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync()); // the failed draft
        Assert.True(await CallAsync()); // typing right away
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.TypingRefresh));

        Assert.Empty(_telegram.Drafts);
        Assert.Equal(1, _telegram.DraftAttempts);
        Assert.Equal([(AnaChat, (int?)null), (AnaChat, (int?)null)], _telegram.Typing);
        Assert.True(_time.GetUtcNow() - TestClock.DefaultStart < TimeSpan.FromSeconds(5), "typing lasts 5 s");
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Starting_the_same_prompt_twice_runs_one_indicator()
    {
        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt);
        _indicator.Start(Ana, AnaChat, prompt);

        Assert.True(await CallAsync());
        Assert.False(await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromMilliseconds(200), Ct));
        Assert.Single(_telegram.Drafts);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task A_new_prompt_on_the_chat_replaces_the_previous_indicator()
    {
        var first = await PromptAsync();
        var second = await PromptAsync();
        _indicator.Start(Ana, AnaChat, first);
        Assert.True(await CallAsync());

        _indicator.Start(Ana, AnaChat, second);
        Assert.True(await CallAsync());
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh));

        Assert.Equal(3, _telegram.Drafts.Count);
        Assert.NotEqual(_telegram.Drafts[0].DraftId, _telegram.Drafts[1].DraftId);
        Assert.Equal(_telegram.Drafts[1].DraftId, _telegram.Drafts[2].DraftId);
        await _indicator.StopAsync(AnaChat);
        await IdleAsync();
    }

    [Fact]
    public async Task It_never_outlives_the_in_flight_timeout()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());

        var refreshes = 0;
        while (await NextCallAsync(TelegramWorkingIndicator.DraftRefresh * 2, step: TelegramWorkingIndicator.DraftRefresh))
        {
            refreshes++;
            Assert.True(refreshes <= GetNextPendingPromptHandler.InFlightTimeout / TelegramWorkingIndicator.DraftRefresh, "kept refreshing past the cap");
        }

        await IdleAsync();
        Assert.True(refreshes > 0);
        Assert.Equal(GetNextPendingPromptHandler.InFlightTimeout, TelegramWorkingIndicator.MaxDuration);
    }

    [Fact]
    public async Task In_topic_mode_the_draft_goes_to_the_assistant_topic()
    {
        _telegram.TopicsEnabled = true;
        await _db.AddAsync(new TelegramLink { UserId = Ana, ChatId = AnaChat, LinkedAt = TestClock.DefaultStart });
        await using (var scope = _scopes.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISaveTelegramTopicHandler>().ExecuteAsync(Ct,
                new SaveTelegramTopicRequest(Ana, AnaChat, WorkspaceProjects.AssistantKey, 42, "Asistente", null, null));
        }

        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt);

        Assert.True(await CallAsync());
        Assert.Equal(42, Assert.Single(_telegram.Drafts).ThreadId);
        Assert.Empty(_telegram.CreatedTopics);
        await _indicator.StopAsync(AnaChat);
    }
}
