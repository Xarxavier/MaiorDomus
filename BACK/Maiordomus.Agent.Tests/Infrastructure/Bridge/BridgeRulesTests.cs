using Maiordomus.Agent.Infrastructure.Bridge;

namespace Maiordomus.Agent.Tests.Infrastructure.Bridge;

public class BridgeRulesTests
{
    [Theory]
    [InlineData("!rm -rf ~")]
    [InlineData("   !ls")]
    [InlineData("hello\n!whoami")]
    [InlineData("\u200B!whoami")]
    [InlineData("ok\n\u200C\u200D\u2060\uFEFF !whoami")]
    public void Text_with_a_line_starting_with_a_bang_is_refused(string text)
    {
        Assert.False(BridgeRules.IsValidText(text));
    }

    [Theory]
    [InlineData("run the tests!")]
    [InlineData("hello\nsay !hi please")]
    public void A_bang_inside_a_line_is_accepted(string text)
    {
        Assert.True(BridgeRules.IsValidText(text));
    }
}
