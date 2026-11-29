namespace Maiordomus.Application.Tests.Support;

/// <summary>A clock tests move by hand, so expiry rules are checked without waiting.</summary>
public sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    public static readonly DateTimeOffset DefaultStart = new(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);

    private DateTimeOffset _now = start;

    public TestClock() : this(DefaultStart)
    {
    }

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
