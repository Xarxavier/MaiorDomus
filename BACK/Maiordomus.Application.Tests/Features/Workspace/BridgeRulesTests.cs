using Maiordomus.Application.Common.Workspace;

namespace Maiordomus.Application.Tests.Features.Workspace;

public class BridgeRulesTests
{
    [Theory]
    [InlineData("!rm -rf ~")]
    [InlineData("   !ls")]
    [InlineData("hello\n!whoami")]
    [InlineData("hello\n\t!whoami")]
    [InlineData("\u200B!whoami")]
    [InlineData("ok\n\u200C\u200D\u2060\uFEFF !whoami")]
    public void Text_with_a_line_starting_with_a_bang_is_shell_mode_and_refused(string text)
    {
        Assert.True(BridgeRules.HasShellModeLine(text));
        Assert.False(BridgeRules.IsValidText(text));
        Assert.False(BridgeRules.IsValid(BridgeCommand.SendText("tab-1", text)));
    }

    [Theory]
    [InlineData("run the tests!")]
    [InlineData("hello\nsay !hi please")]
    [InlineData("a!b")]
    public void A_bang_inside_a_line_is_plain_text(string text)
    {
        Assert.False(BridgeRules.HasShellModeLine(text));
        Assert.True(BridgeRules.IsValidText(text));
    }
}
