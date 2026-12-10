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
    [InlineData("\u2061!whoami")]
    [InlineData("ok\n\u202E!whoami")]
    [InlineData("\U000E0020!whoami")]
    public void Text_with_a_line_starting_with_a_bang_is_refused(string text)
    {
        Assert.True(BridgeRules.HasShellModeLine(text));
        Assert.False(BridgeRules.IsValidText(text));
    }

    [Theory]
    [InlineData("run the tests!")]
    [InlineData("hello\nsay !hi please")]
    [InlineData("family \U0001F468\u200D\U0001F469\u200D\U0001F467")]
    public void A_bang_inside_a_line_is_accepted(string text)
    {
        Assert.True(BridgeRules.IsValidText(text));
    }

    [Theory]
    [InlineData("abc\u202Edef")]
    [InlineData("a\u2061b")]
    [InlineData("hidden\U000E0041tag")]
    [InlineData("bom\uFEFF")]
    public void Unicode_format_characters_are_refused_in_text_and_titles(string text)
    {
        Assert.False(BridgeRules.IsValidText(text));
        Assert.False(BridgeRules.IsValidOpenTabTitle(text));
    }

    [Theory]
    [InlineData("1.12.0", true)]
    [InlineData("1.12", true)]
    [InlineData("2026.12.0.1234", true)]
    [InlineData("1.12.0-beta.2", true)]
    [InlineData("1", false)]
    [InlineData("v1.12.0", false)]
    [InlineData("1.12.0 ", false)]
    [InlineData("1.12.0\n", false)]
    [InlineData("1.1234567.0", false)]
    [InlineData("1.2.3-abcdefghijklmnopqrstu", false)]
    [InlineData("1.2.3-\u202Eexe", false)]
    [InlineData(null, false)]
    public void Versions_are_strict(string? version, bool valid)
    {
        Assert.Equal(valid, BridgeRules.IsValidVersion(version));
    }
}
