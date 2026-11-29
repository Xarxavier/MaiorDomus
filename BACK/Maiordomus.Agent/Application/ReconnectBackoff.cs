namespace Maiordomus.Agent.Application;

/// <summary>
/// Exponential reconnect delay from 1 s to 60 s with ±20 % jitter, so that many agents dropped by
/// the same server restart do not all reconnect in the same instant.
/// </summary>
/// <param name="random">Returns a value in [0, 1]; injected so the sequence is testable.</param>
internal sealed class ReconnectBackoff(Func<double> random)
{
    private static readonly TimeSpan Initial = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Max = TimeSpan.FromSeconds(60);
    private const double JitterRatio = 0.2;

    private int _attempt;

    public ReconnectBackoff()
        : this(Random.Shared.NextDouble)
    {
    }

    public TimeSpan NextDelay()
    {
        var baseSeconds = Math.Min(Max.TotalSeconds, Initial.TotalSeconds * Math.Pow(2, Math.Min(_attempt, 30)));
        _attempt++;
        var jitter = 1 + ((random() * 2) - 1) * JitterRatio;
        return TimeSpan.FromSeconds(Math.Min(Max.TotalSeconds, baseSeconds * jitter));
    }

    /// <summary>Called after a connection was established, so the next outage starts short again.</summary>
    public void Reset() => _attempt = 0;
}
