using Maiordomus.Agent.Application.Updates;
using Microsoft.Extensions.Time.Testing;

namespace Maiordomus.Agent.Tests.Application.Updates;

public class UpdateWatcherTests
{
    private readonly CountingTimeProvider _time = new();
    private readonly List<string> _first = [];
    private readonly List<string> _log = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private UpdateWatcher Watcher(ScriptedChecker checker) =>
        new(checker, _time, line => { lock (_first) { _first.Add(line); } }, line => { lock (_log) { _log.Add(line); } });

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Announces_at_startup_then_logs_once_a_day()
    {
        var checker = new ScriptedChecker("0.4.2", "0.4.2", "0.4.3");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = Watcher(checker).RunAsync(stop.Token);

        await WaitForAsync(() => _time.Timers == 1);
        Assert.Equal(["Update available: 0.4.1 -> 0.4.2. Run `maiordomus-agent update` to install it."], _first);
        Assert.Empty(_log);

        _time.Advance(UpdateWatcher.Interval - TimeSpan.FromMinutes(1));
        await Task.Delay(50, Ct);
        Assert.Equal(1, checker.Checks);

        _time.Advance(TimeSpan.FromMinutes(1));
        await WaitForAsync(() => _time.Timers == 2);
        _time.Advance(UpdateWatcher.Interval);
        await WaitForAsync(() => _time.Timers == 3);

        await stop.CancelAsync();
        await run;
        Assert.Equal(3, checker.Checks);
        Assert.Single(_first);
        Assert.Equal(2, _log.Count);
        Assert.Contains("0.4.3", _log[1]);
        Assert.All(checker.Forced, Assert.False);
    }

    [Fact]
    public async Task Says_nothing_when_up_to_date_or_unknown()
    {
        var checker = new ScriptedChecker("0.4.1", null, "0.4.0");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = Watcher(checker).RunAsync(stop.Token);

        await WaitForAsync(() => _time.Timers == 1);
        _time.Advance(UpdateWatcher.Interval);
        await WaitForAsync(() => _time.Timers == 2);
        _time.Advance(UpdateWatcher.Interval);
        await WaitForAsync(() => _time.Timers == 3);
        await stop.CancelAsync();
        await run;

        Assert.Equal(3, checker.Checks);
        Assert.Empty(_first);
        Assert.Empty(_log);
    }

    [Fact]
    public async Task A_failed_check_is_retried_after_an_hour()
    {
        var checker = new ScriptedChecker(null, "0.4.2");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = Watcher(checker).RunAsync(stop.Token);

        await WaitForAsync(() => _time.Timers == 1);
        _time.Advance(UpdateWatcher.RetryInterval - TimeSpan.FromMinutes(1));
        await Task.Delay(50, Ct);
        Assert.Equal(1, checker.Checks);

        _time.Advance(TimeSpan.FromMinutes(1));
        await WaitForAsync(() => _time.Timers == 2);
        await stop.CancelAsync();
        await run;

        Assert.Equal(2, checker.Checks);
        Assert.Empty(_first);
        Assert.Contains("0.4.2", Assert.Single(_log));
    }

    /// <summary>Counts the delays the watcher starts: once one is registered the watcher is asleep and the clock can move.</summary>
    private sealed class CountingTimeProvider : FakeTimeProvider
    {
        private int _timers;

        public int Timers => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    private sealed class ScriptedChecker(params string?[] latest) : IUpdateChecker
    {
        private int _checks;

        public int Checks => Volatile.Read(ref _checks);

        public List<bool> Forced { get; } = [];

        public Task<UpdateCheckResult> CheckAsync(bool force, CancellationToken ct)
        {
            Forced.Add(force);
            var index = Checks;
            var result = new UpdateCheckResult("0.4.1", index < latest.Length ? latest[index] : null);
            Interlocked.Increment(ref _checks);
            return Task.FromResult(result);
        }
    }
}
