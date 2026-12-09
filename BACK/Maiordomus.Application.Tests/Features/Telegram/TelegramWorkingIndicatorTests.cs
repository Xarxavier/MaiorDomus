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
        Assert.Equal(string.Empty, draft.Text);
        Assert.False(draft.CanStop);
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

    [Fact]
    public async Task With_can_stop_every_draft_offers_the_stop_button()
    {
        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt, canStop: true);
        Assert.True(await CallAsync());
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh));

        Assert.Equal(2, _telegram.Drafts.Count);
        Assert.All(_telegram.Drafts, d => Assert.True(d.CanStop));
        Assert.Equal([string.Empty, "Thinking… · 0:20"], _telegram.Drafts.Select(d => d.Text));
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Starting_the_same_prompt_again_with_can_stop_adds_the_button_from_the_next_refresh()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());

        _indicator.Start(Ana, AnaChat, prompt, canStop: true);
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh));

        Assert.Equal([false, true], _telegram.Drafts.Select(d => d.CanStop));
        Assert.Equal(_telegram.Drafts[0].DraftId, _telegram.Drafts[1].DraftId);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Progress_shows_its_label_at_once_and_on_later_refreshes()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt, canStop: true);
        Assert.True(await CallAsync());

        _time.Advance(TelegramWorkingIndicator.ProgressThrottle);
        await _indicator.ShowProgressAsync(AnaChat, prompt, "💰 Checking your finances…");
        Assert.True(await CallAsync());
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh));

        Assert.Equal(
            [(string.Empty, true), ("💰 Checking your finances… · 0:02", true), ("💰 Checking your finances… · 0:20", true)],
            _telegram.Drafts.Select(d => (d.Text, d.CanStop)));
        Assert.Single(_telegram.Drafts.Select(d => d.DraftId).Distinct());
        Assert.Empty(_telegram.Typing);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Progress_for_another_prompt_or_chat_changes_nothing()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());

        await _indicator.ShowProgressAsync(AnaChat, Guid.NewGuid(), "🔧 Working…");
        await _indicator.ShowProgressAsync(AnaChat + 1, prompt, "🔧 Working…");
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh));

        Assert.Equal([string.Empty, "Thinking… · 0:20"], _telegram.Drafts.Select(d => d.Text));
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Progress_after_stop_sends_nothing()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());
        await _indicator.StopAsync(AnaChat, prompt);

        await _indicator.ShowProgressAsync(AnaChat, prompt, "🔧 Working…");
        await IdleAsync();

        Assert.False(await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromMilliseconds(100), Ct));
        Assert.Single(_telegram.Drafts);
    }

    [Fact]
    public async Task Stop_waits_for_a_progress_draft_in_progress_and_nothing_follows()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _telegram.DraftGate = gate;
        _time.Advance(TelegramWorkingIndicator.ProgressThrottle);

        var progress = _indicator.ShowProgressAsync(AnaChat, prompt, "🔧 Working…");
        var stop = _indicator.StopAsync(AnaChat, prompt);
        await Task.Delay(100, Ct);
        Assert.False(stop.IsCompleted, "stop returned while a draft was still being sent");

        gate.SetResult();
        await Task.WhenAll(progress, stop).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var drafts = _telegram.Drafts.Count;
        await IdleAsync();
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(drafts, _telegram.Drafts.Count);
        Assert.Equal(2, drafts);
    }

    [Fact]
    public async Task A_stalled_draft_never_holds_the_reply_beyond_the_stop_bound_and_nothing_follows_it()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), _indicator.StopWait);
        var channel = new TelegramChatChannel(_telegram, NullLogger<TelegramChatChannel>.Instance, working: _indicator);
        var prompt = await PromptAsync();
        // Telegram never answers the draft call (until it is aborted).
        _telegram.DraftGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await channel.ShowWorkingAsync(Ana, prompt, AnaChat.ToString(), canStop: true, Ct);
        for (var i = 0; i < 100 && _telegram.DraftAttempts == 0; i++)
        {
            await Task.Delay(20, Ct);
        }

        Assert.Equal(1, _telegram.DraftAttempts);

        // The stop waits for the stalled call, on the indicator's clock, exactly as long as its bound.
        var stop = channel.StopWorkingAsync(AnaChat.ToString(), prompt, Ct);
        await Task.Delay(100, Ct);
        Assert.False(stop.IsCompleted, "the stop gave up on the call in progress before its bound");
        _time.Advance(_indicator.StopWait - TimeSpan.FromMilliseconds(1));
        await Task.Delay(100, Ct);
        Assert.False(stop.IsCompleted, "the stop gave up on the call in progress before its bound");
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await stop.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(await channel.SendAsync(AnaChat.ToString(), "the reply", Ct));

        Assert.Equal("the reply", Assert.Single(_telegram.Sent).Text);
        await IdleAsync();
        _time.Advance(TimeSpan.FromMinutes(1));
        await _indicator.ShowProgressAsync(AnaChat, prompt, "🔧 Working…");
        Assert.Equal(1, _telegram.DraftAttempts);
        Assert.Empty(_telegram.Drafts);
        Assert.Empty(_telegram.Typing);
    }

    [Fact]
    public async Task A_stop_while_the_draft_fails_sends_no_typing_afterwards()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _telegram.DraftGate = gate;
        _telegram.DraftFailure = new InvalidOperationException("drafts not allowed here");
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        for (var i = 0; i < 100 && _telegram.DraftAttempts == 0; i++)
        {
            await Task.Delay(20, Ct);
        }

        // Stop marks the run stopped at once, then waits (bounded) for the failing draft call.
        var stop = _indicator.StopAsync(AnaChat, prompt);
        gate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await IdleAsync();

        Assert.Empty(_telegram.Typing);
    }

    [Fact]
    public async Task With_the_typing_fallback_progress_shows_no_label()
    {
        _telegram.DraftFailure = new InvalidOperationException("drafts not allowed here");
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt, canStop: true);
        Assert.True(await CallAsync()); // the failed draft
        Assert.True(await CallAsync()); // typing right away

        await _indicator.ShowProgressAsync(AnaChat, prompt, "🔧 Working…");
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.TypingRefresh));

        Assert.Equal(1, _telegram.DraftAttempts);
        Assert.Empty(_telegram.Drafts);
        Assert.Equal(2, _telegram.Typing.Count);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task The_running_prompt_is_found_by_its_draft_id_only()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt, canStop: true);
        Assert.True(await CallAsync());
        var draftId = TelegramWorkingIndicator.DraftId(prompt);

        Assert.Equal((Ana, prompt), _indicator.FindByDraft(AnaChat, draftId));
        Assert.Null(_indicator.FindByDraft(AnaChat, draftId + 1));
        Assert.Null(_indicator.FindByDraft(AnaChat + 1, draftId));

        await _indicator.StopAsync(AnaChat);
        Assert.Null(_indicator.FindByDraft(AnaChat, draftId));
    }
}
