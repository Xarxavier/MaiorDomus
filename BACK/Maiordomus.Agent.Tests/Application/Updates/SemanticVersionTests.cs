using Maiordomus.Agent.Application.Updates;

namespace Maiordomus.Agent.Tests.Application.Updates;

public class SemanticVersionTests
{
    [Theory]
    [InlineData("0.4.2", "0.4.1")]
    [InlineData("0.5.0", "0.4.9")]
    [InlineData("1.0.0", "0.99.99")]
    [InlineData("0.4.10", "0.4.9")]
    [InlineData("1.0.0", "1.0.0-rc.1")]
    [InlineData("1.0.0-rc.1", "1.0.0-beta.11")]
    [InlineData("1.0.0-beta.11", "1.0.0-beta.2")]
    [InlineData("1.0.0-alpha.beta", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha")]
    public void Newer_versions_follow_semver_precedence(string newer, string older)
    {
        Assert.True(SemanticVersion.IsNewer(newer, older));
        Assert.False(SemanticVersion.IsNewer(older, newer));
    }

    [Theory]
    [InlineData("0.4.1", "0.4.1")]
    [InlineData("0.4.1+abc123", "0.4.1")]
    [InlineData(" 0.4.1 ", "0.4.1")]
    public void Equal_versions_and_build_metadata_are_not_newer(string candidate, string current)
    {
        Assert.False(SemanticVersion.IsNewer(candidate, current));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("1.2")]
    [InlineData("1.2.3.beta")]
    [InlineData("v1.2.3")]
    [InlineData("01.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-rc..1")]
    [InlineData("1.2.3-01")]
    [InlineData("1.2.3-rc_1")]
    [InlineData("-1.2.3")]
    [InlineData("99999999999999999999.0.0")]
    [InlineData("1.2.3 <script>")]
    public void Garbage_is_not_a_version_and_never_newer(string? text)
    {
        Assert.Null(SemanticVersion.Parse(text));
        Assert.False(SemanticVersion.IsNewer(text, "0.0.1"));
        Assert.False(SemanticVersion.IsNewer("9.9.9", text));
    }

    [Fact]
    public void Parsing_keeps_the_prerelease_and_drops_build_metadata()
    {
        Assert.Equal("1.2.3-rc.1", SemanticVersion.Parse("1.2.3-rc.1+build.5")!.ToString());
    }
}
