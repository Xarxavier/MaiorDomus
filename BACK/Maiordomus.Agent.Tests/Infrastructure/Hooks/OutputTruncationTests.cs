using Maiordomus.Agent.Infrastructure.Hooks;

namespace Maiordomus.Agent.Tests.Infrastructure.Hooks;

public class OutputTruncationTests
{
    [Fact]
    public void Output_within_the_limit_is_unchanged()
    {
        Assert.Equal("short", BoundedOutput.Truncate("short"));
    }

    [Fact]
    public void Output_over_sixteen_kilobytes_is_truncated_and_marked()
    {
        var big = new string('x', 20_000);

        var truncated = BoundedOutput.Truncate(big);

        Assert.StartsWith(new string('x', BoundedOutput.MaxChars), truncated);
        Assert.EndsWith(BoundedOutput.TruncatedMarker, truncated);
        Assert.Equal(16 * 1024, BoundedOutput.MaxChars);
    }
}
