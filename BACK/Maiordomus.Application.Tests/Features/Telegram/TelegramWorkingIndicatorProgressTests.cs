using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>
/// The indicator tells the user the assistant is still at it: the draft shows the label and the time since the prompt went
/// out, progress drafts are throttled, and a failed refresh never ends the indicator for the rest of the prompt.
/// </summary>
public class TelegramWorkingIndicatorProgressTests
{
    private const long AnaChat = 100;
    private const string Working = "🔧 Working…";
    private static readonly Guid Ana = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly FakeTimeProvider _time = new(TestClock.DefaultStart);
    private readonly FakeTelegramApi _telegram = new();
    private readonly TelegramBackgroundWork _background = new();
    private readonly CountingLogger _log = new();
    private readonly IServiceScopeFactory _scopes;
    private readonly TelegramWorkingIndicator _indicator;

    public TelegramWorkingIndicatorProgressTests()
    {
        _scopes = Scopes(_db, _time);
        var topics = new TelegramTopics(_telegram, new FakeBotInfo(), _scopes, _time, Microsoft.Extensions.Logging.Abstractions.NullLogger<TelegramTopics>.Instance);
        _indicator = new TelegramWorkingIndicator(_telegram, _scopes, _time, _background, _log, topics);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TimeSpan Elapsed => _time.GetUtcNow() - TestClock.DefaultStart;

    private async Task<Guid> PromptAsync()
    {
        var message = new ConversationMessage
        {
            Id = Guid.NewGuid(), ConversationId = Guid.NewGuid(), UserId = Ana, Direction = ConversationMessageDirection.Inbound,
            Text = "hi", Status = ConversationMessageStatus.Delivered, CreatedAt = _time.GetUtcNow(), DeliveredAt = _time.GetUtcNow(),
        };
        await _db.AddAsync(message);
        return message.Id;
    }

    private async Task<bool> CallAsync() => await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromSeconds(5), Ct);

    private async Task<bool> NoCallAsync() => !await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromMilliseconds(150), Ct);

    /// <summary>Waits for the next draft or typing call, moving the clock a step at a time so the loop's delay can fire.</summary>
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

    private Task IdleAsync() => _background.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);

    [Theory]
    [InlineData(null, 0, "")]
    [InlineData(null, 40, "Thinking… · 0:40")]
    [InlineData(Working, 0, "🔧 Working… · 0:00")]
    [InlineData(Working, 100, "🔧 Working… · 1:40")]
    [InlineData("💰 Checking your finances…", 600, "💰 Checking your finances… · 10:00")]
    public void The_draft_shows_the_label_and_the_elapsed_time(string? label, int seconds, string expected)
    {
        Assert.Equal(expected, TelegramWorkingIndicator.DraftText(label, TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public async Task The_elapsed_time_advances_on_every_refresh()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());

        for (var i = 0; i < 3; i++)
        {
            Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh));
        }

        Assert.Equal(["", "Thinking… · 0:20", "Thinking… · 0:40", "Thinking… · 1:00"], _telegram.Drafts.Select(d => d.Text));
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task A_tool_label_stays_while_no_new_progress_comes_and_its_time_keeps_moving()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());
        _time.Advance(TimeSpan.FromSeconds(5));
        await _indicator.ShowProgressAsync(AnaChat, prompt, Working);
        Assert.True(await CallAsync());

        // Well over 30 s without any progress.
        for (var i = 0; i < 3; i++)
        {
            Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh));
        }

        Assert.Equal(["", "🔧 Working… · 0:05", "🔧 Working… · 0:20", "🔧 Working… · 0:40", "🔧 Working… · 1:00"],
            _telegram.Drafts.Select(d => d.Text));
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Progress_right_after_a_draft_waits_for_the_throttle_and_only_the_latest_label_goes_out()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());

        await _indicator.ShowProgressAsync(AnaChat, prompt, "🧠 Looking through memory…");
        await _indicator.ShowProgressAsync(AnaChat, prompt, Working);
        Assert.True(await NoCallAsync(), "a progress draft went out within the throttle window");

        _time.Advance(TelegramWorkingIndicator.ProgressThrottle);
        Assert.True(await CallAsync());
        Assert.True(await NoCallAsync());

        Assert.Equal(["", "🔧 Working… · 0:02"], _telegram.Drafts.Select(d => d.Text));
        await _indicator.StopAsync(AnaChat);
        await IdleAsync();
    }

    [Fact]
    public async Task Progress_after_the_throttle_window_goes_out_at_once()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());
        _time.Advance(TelegramWorkingIndicator.ProgressThrottle);

        await _indicator.ShowProgressAsync(AnaChat, prompt, Working);
        Assert.True(await CallAsync());
        await _indicator.ShowProgressAsync(AnaChat, prompt, "📝 Working on your notes…");
        Assert.True(await NoCallAsync());
        _time.Advance(TelegramWorkingIndicator.ProgressThrottle);
        Assert.True(await CallAsync());

        Assert.Equal(["", "🔧 Working… · 0:02", "📝 Working on your notes… · 0:04"], _telegram.Drafts.Select(d => d.Text));
        await _indicator.StopAsync(AnaChat);
        await IdleAsync();
    }

    [Fact]
    public async Task A_pending_progress_draft_is_dropped_when_the_indicator_stops()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());
        await _indicator.ShowProgressAsync(AnaChat, prompt, Working);

        await _indicator.StopAsync(AnaChat, prompt);
        await IdleAsync();
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.True(await NoCallAsync());
        Assert.Single(_telegram.Drafts);
    }

    [Fact]
    public async Task Failing_refreshes_back_off_log_one_warning_and_the_indicator_carries_on()
    {
        _telegram.DraftFailure = new InvalidOperationException("drafts not allowed here");
        // "typing" fails twice: once on the network, once with an HTTP timeout (a cancellation nobody asked for).
        _telegram.TypingFailures.Enqueue(new HttpRequestException("reset"));
        _telegram.TypingFailures.Enqueue(new TaskCanceledException("timed out", new TimeoutException()));
        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync()); // the refused draft
        Assert.True(await CallAsync()); // typing fails
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.FailureBackoff)); // typing fails again
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.FailureBackoff * 2)); // typing works

        Assert.Single(_telegram.Typing);
        Assert.Equal(1, _log.Warnings);
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.TypingRefresh));
        Assert.Equal(2, _telegram.Typing.Count);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task A_failed_topic_lookup_is_retried_on_the_next_tick()
    {
        _telegram.TopicsEnabledFailures.Enqueue(new HttpRequestException("getMe failed"));
        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt);

        Assert.True(await NextCallAsync(TelegramWorkingIndicator.FailureBackoff));
        Assert.Single(_telegram.Drafts);
        Assert.Equal(1, _log.Warnings);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task A_draft_timing_out_shows_typing_that_once_and_drafts_resume()
    {
        _telegram.DraftFailures.Enqueue(new TaskCanceledException("timed out", new TimeoutException()));
        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync()); // the draft times out
        Assert.True(await CallAsync()); // typing for this tick
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.TypingRefresh));
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh));

        Assert.Single(_telegram.Typing);
        Assert.Equal(2, _telegram.Drafts.Count);
        Assert.Equal(3, _telegram.DraftAttempts);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Flood_control_on_a_draft_waits_for_retry_after_and_keeps_drafts()
    {
        _telegram.DraftFailures.Enqueue(new TelegramRateLimitedException(TimeSpan.FromSeconds(7)));
        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync()); // rate-limited
        Assert.True(await NextCallAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(TimeSpan.FromSeconds(7), Elapsed);
        Assert.Empty(_telegram.Typing);
        Assert.Equal("Thinking… · 0:07", Assert.Single(_telegram.Drafts).Text);
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh));
        Assert.Equal(2, _telegram.Drafts.Count);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Progress_during_flood_control_waits_for_the_next_refresh()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());
        _time.Advance(TelegramWorkingIndicator.ProgressThrottle);
        _telegram.DraftFailures.Enqueue(new TelegramRateLimitedException(TimeSpan.FromSeconds(30)));
        await _indicator.ShowProgressAsync(AnaChat, prompt, "🧠 Looking through memory…");
        Assert.True(await CallAsync()); // rate-limited

        await _indicator.ShowProgressAsync(AnaChat, prompt, Working);
        Assert.True(await NoCallAsync());
        Assert.True(await NextCallAsync(TimeSpan.FromSeconds(40)));

        Assert.Equal(["", "🔧 Working… · 0:32"], _telegram.Drafts.Select(d => d.Text));
        await _indicator.StopAsync(AnaChat);
        await IdleAsync();
    }

    [Fact]
    public async Task The_deadline_counts_from_the_latest_dispatch()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());
        while (Elapsed < TimeSpan.FromMinutes(9))
        {
            Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh * 2, step: TelegramWorkingIndicator.DraftRefresh));
        }

        // Sent again (another agent took it): ten more minutes from now.
        var resentAt = Elapsed;
        _indicator.Start(Ana, AnaChat, prompt);
        var last = Elapsed;
        while (await NextCallAsync(TelegramWorkingIndicator.DraftRefresh * 2, step: TelegramWorkingIndicator.DraftRefresh))
        {
            last = Elapsed;
        }

        await IdleAsync();
        Assert.True(last > TimeSpan.FromMinutes(10), $"stopped at {last}, ten minutes after the first dispatch");
        Assert.True(last <= resentAt + TelegramWorkingIndicator.MaxDuration, $"ran until {last}, past the cap of the latest dispatch");
    }

    [Fact]
    public async Task After_a_stop_the_same_prompt_sent_again_keeps_counting_from_its_first_dispatch()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());
        await _indicator.StopAsync(AnaChat, prompt);
        await IdleAsync();

        // Its agent reconnected a minute later and got it again.
        _time.Advance(TimeSpan.FromMinutes(1));
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh));

        Assert.Equal(["", "Thinking… · 1:00", "Thinking… · 1:20"], _telegram.Drafts.Select(d => d.Text));
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task The_cap_still_counts_from_the_latest_dispatch_after_a_restart()
    {
        var prompt = await PromptAsync();
        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());
        await _indicator.StopAsync(AnaChat, prompt);
        await IdleAsync();
        _time.Advance(TimeSpan.FromMinutes(9));

        _indicator.Start(Ana, AnaChat, prompt);
        var last = Elapsed;
        while (await NextCallAsync(TelegramWorkingIndicator.DraftRefresh * 2, step: TelegramWorkingIndicator.DraftRefresh))
        {
            last = Elapsed;
        }

        await IdleAsync();
        Assert.True(last > TimeSpan.FromMinutes(18), $"stopped at {last}");
        Assert.True(last < TimeSpan.FromMinutes(19), $"ran until {last}");
    }

    [Fact]
    public async Task Another_prompt_on_the_chat_starts_counting_from_zero()
    {
        var first = await PromptAsync();
        _indicator.Start(Ana, AnaChat, first);
        Assert.True(await CallAsync());
        // Step the clock until the first prompt refreshes: a single jump could land before the loop
        // has registered its delay, and then the refresh would never fire.
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.DraftRefresh * 2, step: TimeSpan.FromSeconds(5)));

        var second = await PromptAsync();
        _indicator.Start(Ana, AnaChat, second);
        Assert.True(await CallAsync());

        Assert.Equal("", _telegram.Drafts.First(d => d.DraftId == TelegramWorkingIndicator.DraftId(second)).Text);
        await _indicator.StopAsync(AnaChat);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task A_rate_limit_that_is_over_by_the_time_the_call_returns_never_ends_the_indicator(int retryAfterSeconds)
    {
        // The draft call takes longer than retry_after: the computed wait is zero or negative.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _telegram.DraftGate = hold;
        _telegram.DraftFailures.Enqueue(new TelegramRateLimitedException(TimeSpan.FromSeconds(retryAfterSeconds)));
        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt);
        for (var i = 0; i < 100 && _telegram.DraftAttempts == 0; i++)
        {
            await Task.Delay(20, Ct);
        }

        _time.Advance(TimeSpan.FromSeconds(retryAfterSeconds + 5));
        _telegram.DraftGate = null;
        hold.SetResult();
        Assert.True(await CallAsync()); // rate-limited

        // retry_after counts from Telegram's answer; a zero one still waits the minimum instead of spinning or throwing.
        var answeredAt = Elapsed;
        Assert.True(await NextCallAsync(TimeSpan.FromSeconds(retryAfterSeconds) + TelegramWorkingIndicator.MinimumWait));
        Assert.Equal(answeredAt + (retryAfterSeconds == 0 ? TelegramWorkingIndicator.MinimumWait : TimeSpan.FromSeconds(retryAfterSeconds)), Elapsed);
        Assert.Single(_telegram.Drafts);
        Assert.Equal(0, _log.Warnings);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Typing_rate_limited_waits_for_retry_after()
    {
        _telegram.DraftFailure = new InvalidOperationException("drafts not allowed here");
        _telegram.TypingFailures.Enqueue(new TelegramRateLimitedException(TimeSpan.FromSeconds(9)));
        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync()); // the refused draft
        Assert.True(await CallAsync()); // typing rate-limited
        Assert.True(await NextCallAsync(TimeSpan.FromSeconds(12)));

        Assert.Equal(TimeSpan.FromSeconds(9), Elapsed);
        Assert.Single(_telegram.Typing);
        Assert.Equal(0, _log.Warnings);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Flood_control_hit_by_any_sender_holds_the_drafts_too()
    {
        var health = new TelegramHealth(_time, Microsoft.Extensions.Logging.Abstractions.NullLogger<TelegramHealth>.Instance);
        var indicator = new TelegramWorkingIndicator(_telegram, _scopes, _time, _background, _log, health: health);
        health.Block(TimeSpan.FromSeconds(6));
        var prompt = await PromptAsync();

        indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await NoCallAsync());
        Assert.True(await NextCallAsync(TimeSpan.FromSeconds(8)));

        Assert.Equal(TimeSpan.FromSeconds(6), Elapsed);
        Assert.Single(_telegram.Drafts);
        await indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Only_the_first_failure_of_a_run_carries_the_stack_trace()
    {
        _telegram.DraftFailure = new InvalidOperationException("drafts not allowed here");
        _telegram.TypingFailures.Enqueue(new HttpRequestException("reset"));
        _telegram.TypingFailures.Enqueue(new HttpRequestException("reset"));
        var prompt = await PromptAsync();

        _indicator.Start(Ana, AnaChat, prompt);
        Assert.True(await CallAsync());
        Assert.True(await CallAsync());
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.FailureBackoff));
        Assert.True(await NextCallAsync(TelegramWorkingIndicator.FailureBackoff * 2));

        Assert.Equal([true, false], _log.Failures);
        await _indicator.StopAsync(AnaChat);
    }

    private sealed class CountingLogger : ILogger<TelegramWorkingIndicator>
    {
        private readonly List<bool> _failures = [];
        private int _warnings;

        public int Warnings => Volatile.Read(ref _warnings);

        /// <summary>Per logged refresh failure, in order: whether it carried the exception (its stack trace).</summary>
        public IReadOnlyList<bool> Failures
        {
            get
            {
                lock (_failures)
                {
                    return [.. _failures];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Interlocked.Increment(ref _warnings);
            }

            if (formatter(state, exception).StartsWith("Refreshing the working indicator", StringComparison.Ordinal))
            {
                lock (_failures)
                {
                    _failures.Add(exception is not null);
                }
            }
        }
    }
}
