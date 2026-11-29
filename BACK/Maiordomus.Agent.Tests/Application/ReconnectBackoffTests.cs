using Maiordomus.Agent.Application;

namespace Maiordomus.Agent.Tests.Application;

public class ReconnectBackoffTests
{
    [Fact]
    public void Without_jitter_delays_double_from_one_second_and_cap_at_sixty()
    {
        var backoff = new ReconnectBackoff(() => 0.5);

        var delays = Enumerable.Range(0, 9).Select(_ => backoff.NextDelay().TotalSeconds).ToArray();

        Assert.Equal([1, 2, 4, 8, 16, 32, 60, 60, 60], delays);
    }

    [Fact]
    public void Jitter_stays_within_twenty_percent_and_never_exceeds_the_cap()
    {
        var low = new ReconnectBackoff(() => 0.0);
        var high = new ReconnectBackoff(() => 1.0);

        Assert.Equal(0.8, low.NextDelay().TotalSeconds, 3);
        Assert.Equal(1.2, high.NextDelay().TotalSeconds, 3);
        for (var i = 0; i < 10; i++)
        {
            Assert.True(high.NextDelay() <= TimeSpan.FromSeconds(60));
        }
    }

    [Fact]
    public void Reset_starts_again_from_one_second()
    {
        var backoff = new ReconnectBackoff(() => 0.5);
        backoff.NextDelay();
        backoff.NextDelay();

        backoff.Reset();

        Assert.Equal(TimeSpan.FromSeconds(1), backoff.NextDelay());
    }
}
