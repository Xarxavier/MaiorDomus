using Maiordomus.Agent.Application;
using Microsoft.Extensions.Time.Testing;

namespace Maiordomus.Agent.Tests.Application;

public class DormantWaiterTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly ScriptedState _state = new();
    private readonly List<string> _log = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A random of 0.5 is the middle of the jitter range: exactly <see cref="DormantWaiter.PollInterval"/>.</summary>
    private DormantWaiter Waiter() => new(_state.WithClock(_time), _time, line =>
    {
        lock (_log)
        {
            _log.Add(line);
        }
    }, random: () => 0.5);

    [Theory]
    [InlineData(0.0, 27)]
    [InlineData(0.5, 30)]
    [InlineData(0.999999, 33)]
    public void Each_wait_is_30_seconds_with_ten_percent_jitter(double unit, int seconds)
    {
        Assert.Equal(seconds, DormantWaiter.NextDelay(unit).TotalSeconds, precision: 3);
    }

    /// <summary>
    /// Moves the clock a second at a time until the next poll was made. The waiter registers its next delay
    /// after the previous poll, maybe a little later, so stepping never skips a poll.
    /// </summary>
    private async Task NextPollAsync(int expectedPolls)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_state.Polls < expectedPolls)
        {
            Assert.True(DateTime.UtcNow < deadline, "The poll did not happen.");
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(2, Ct);
        }
    }

    [Fact]
    public async Task Polls_every_30_seconds_and_returns_once_awake_with_the_work_switch()
    {
        _state.Answers.Enqueue(new AgentStateProbe(AgentStateStatus.Asleep));
        _state.Answers.Enqueue(new AgentStateProbe(AgentStateStatus.Awake, WorkEnabled: false));
        var start = _time.GetUtcNow();

        var waiting = Waiter().WaitUntilAwakeAsync(Ct);
        _time.Advance(DormantWaiter.PollInterval - TimeSpan.FromSeconds(1));
        await Task.Delay(50, Ct);
        Assert.Equal(0, _state.Polls);
        await NextPollAsync(1);
        Assert.False(waiting.IsCompleted);
        await NextPollAsync(2);
        var workEnabled = await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(TimeSpan.FromSeconds(30), DormantWaiter.PollInterval);
        Assert.False(workEnabled);
        Assert.Equal(2, _state.Polls);
        Assert.Equal(start + DormantWaiter.PollInterval, _state.PolledAt[0]);
        Assert.True(_state.PolledAt[1] - _state.PolledAt[0] >= DormantWaiter.PollInterval);
    }

    [Fact]
    public async Task Network_errors_and_rejected_tokens_keep_it_polling_and_are_logged_once_each()
    {
        _state.Answers.Enqueue(new AgentStateProbe(AgentStateStatus.Unreachable));
        _state.Answers.Enqueue(new AgentStateProbe(AgentStateStatus.Unreachable));
        _state.Answers.Enqueue(new AgentStateProbe(AgentStateStatus.Rejected));
        _state.Answers.Enqueue(new AgentStateProbe(AgentStateStatus.Awake, WorkEnabled: true));

        var waiting = Waiter().WaitUntilAwakeAsync(Ct);
        for (var poll = 1; poll <= 4; poll++)
        {
            await NextPollAsync(poll);
        }

        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(2, _log.Count);
        Assert.Contains("reach the server", _log[0]);
        Assert.Contains("rejected the token", _log[1]);
    }

    [Fact]
    public async Task Cancelling_stops_the_wait()
    {
        using var stop = new CancellationTokenSource();
        var waiting = Waiter().WaitUntilAwakeAsync(stop.Token);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, _state.Polls);
    }

    private sealed class ScriptedState : IAgentStateSource
    {
        private int _polls;

        public Queue<AgentStateProbe> Answers { get; } = new();

        private TimeProvider _clock = TimeProvider.System;

        public int Polls => Volatile.Read(ref _polls);

        public List<DateTimeOffset> PolledAt { get; } = [];

        public ScriptedState WithClock(TimeProvider clock)
        {
            _clock = clock;
            return this;
        }

        public Task<AgentStateProbe> GetAsync(CancellationToken ct)
        {
            var answer = Answers.Count == 0 ? new AgentStateProbe(AgentStateStatus.Asleep) : Answers.Dequeue();
            PolledAt.Add(_clock.GetUtcNow());
            Interlocked.Increment(ref _polls);
            return Task.FromResult(answer);
        }
    }
}
