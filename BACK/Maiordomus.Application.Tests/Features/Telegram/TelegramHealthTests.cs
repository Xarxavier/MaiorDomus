using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>One shared view of Telegram: flood control holds every sender; an outage is logged once when it starts and once when it ends.</summary>
public class TelegramHealthTests
{
    private readonly FakeTimeProvider _time = new(TestClock.DefaultStart);
    private readonly RecordingLogger _log = new();

    [Fact]
    public void Flood_control_holds_until_retry_after_and_a_shorter_one_never_shortens_it()
    {
        var health = new TelegramHealth(_time, _log);

        health.Block(TimeSpan.FromSeconds(10));
        health.Block(TimeSpan.FromSeconds(2));
        _time.Advance(TimeSpan.FromSeconds(4));

        Assert.Equal(TimeSpan.FromSeconds(6), health.Remaining);
        _time.Advance(TimeSpan.FromSeconds(7));
        Assert.Equal(TimeSpan.Zero, health.Remaining);
    }

    [Fact]
    public void An_outage_logs_one_warning_when_it_starts_and_one_info_when_it_ends()
    {
        var health = new TelegramHealth(_time, _log);

        health.Reachable();
        health.Unreachable(new HttpRequestException("down"));
        health.Unreachable(new HttpRequestException("down"));
        health.Unreachable(new TaskCanceledException());
        health.Reachable();
        health.Reachable();

        Assert.Equal([LogLevel.Warning, LogLevel.Information], _log.Levels);
    }

    [Fact]
    public void A_huge_retry_after_is_capped()
    {
        var health = new TelegramHealth(_time, _log);

        health.Block(TimeSpan.FromHours(1));

        Assert.Equal(TelegramHealth.MaxBlock, health.Remaining);
    }

    [Fact]
    public void A_wall_clock_step_back_never_stretches_flood_control()
    {
        var clock = new SteppingClock();
        var health = new TelegramHealth(clock, _log);
        health.Block(TimeSpan.FromSeconds(10));

        clock.WallClock -= TimeSpan.FromHours(1);
        clock.Ticks += 4 * clock.TimestampFrequency;

        Assert.Equal(TimeSpan.FromSeconds(6), health.Remaining);
    }

    [Fact]
    public void Flood_control_logs_once_when_it_starts_and_once_when_it_ends()
    {
        var health = new TelegramHealth(_time, _log);

        health.Block(TimeSpan.FromSeconds(5));
        health.Block(TimeSpan.FromSeconds(3));
        _ = health.Remaining;
        _time.Advance(TimeSpan.FromSeconds(5));
        _ = health.Remaining;
        _ = health.Remaining;

        Assert.Equal([LogLevel.Warning, LogLevel.Information], _log.Levels);
    }

    /// <summary>Wall clock and monotonic clock moved separately, as when the system time is corrected.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        public DateTimeOffset WallClock { get; set; } = TestClock.DefaultStart;
        public long Ticks { get; set; } = 1_000_000;

        public override DateTimeOffset GetUtcNow() => WallClock;

        public override long GetTimestamp() => Ticks;
    }

    private sealed class RecordingLogger : ILogger<TelegramHealth>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Levels.Add(logLevel);
    }
}
