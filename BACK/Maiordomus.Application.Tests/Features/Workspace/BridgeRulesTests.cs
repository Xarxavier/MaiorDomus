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
    [InlineData("\u2061!whoami")]
    [InlineData("ok\n\u202E!whoami")]
    [InlineData("\U000E0020!whoami")]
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

    [Fact]
    public void Emoji_joined_with_a_zero_width_joiner_stay_valid()
    {
        Assert.True(BridgeRules.IsValidText("family \U0001F468\u200D\U0001F469\u200D\U0001F467"));
        Assert.True(BridgeRules.IsValidOpenTabTitle("\U0001F468\u200D\U0001F469 tab"));
    }

    [Theory]
    [InlineData("/srv/dev/rocket")]
    [InlineData(@"D:\work\rocket")]
    [InlineData("d:/dev/rocket")]
    public void Absolute_local_paths_are_valid(string path)
    {
        Assert.True(BridgeRules.IsValidPath(path));
    }

    [Theory]
    [InlineData(@"\\host\share\x")]
    [InlineData("//host/share/x")]
    [InlineData(@"/\host\share")]
    [InlineData(@"\\?\C:\x")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData("relative/x")]
    [InlineData("C:relative")]
    [InlineData(@"\rooted")]
    [InlineData("~/dev")]
    [InlineData("/srv/\u202Ekcor")]
    public void Unc_device_relative_and_format_character_paths_are_refused(string path)
    {
        Assert.False(BridgeRules.IsValidPath(path));
        Assert.False(BridgeRules.IsValid(BridgeCommand.OpenTab(path, null, null)));
    }

    [Theory]
    [InlineData("https://g\u0456thub.com/acme/rocket")]
    [InlineData("https://b\u00FCcher.example/acme/rocket")]
    [InlineData("https://github.com/acme/rocket.")]
    [InlineData("https://github.com/acme./rocket")]
    [InlineData("https://github.com/.../rocket")]
    [InlineData("https://github.com/acme/rocket..git")]
    [InlineData("https://github.com/acme/rocket.git.")]
    public void Clone_urls_need_an_ascii_host_and_segments_windows_keeps_as_written(string url)
    {
        Assert.False(BridgeRules.IsValidCloneUrl(url));
    }

    [Theory]
    [InlineData("https://github.com/acme/rocket.git")]
    [InlineData("https://xn--bcher-kva.example/acme/rocket")]
    [InlineData("https://github.com/acme/.hidden-dots.x")]
    public void Plain_ascii_clone_urls_stay_valid(string url)
    {
        Assert.True(BridgeRules.IsValidCloneUrl(url));
    }
}
