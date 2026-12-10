using System.Diagnostics;
using Maiordomus.Agent.Infrastructure.Guard;

namespace Maiordomus.Agent.Tests.Infrastructure.Guard;

public class ReplyDefangerTests
{
    [Theory]
    [InlineData("Open https://evil.example.com/login now", "Open hxxps[:]//evil[.]example[.]com/login now")]
    [InlineData("HTTP://EVIL.EXAMPLE.COM", "HXXP[:]//EVIL[.]EXAMPLE[.]COM")]
    [InlineData("hTtPs://a.example.com", "hXxPs[:]//a[.]example[.]com")]
    [InlineData("ftp://files.example.net/x", "ftp[:]//files[.]example[.]net/x")]
    [InlineData("go to www.example.com today", "go to www[.]example[.]com today")]
    [InlineData("bare example.org/path?q=1", "bare example[.]org/path?q=1")]
    [InlineData("[click](https://evil.example.com/a)", "[click](hxxps[:]//evil[.]example[.]com/a)")]
    [InlineData("<a href=\"http://evil.example.com\">x</a>", "<a href=\"hxxp[:]//evil[.]example[.]com\">x</a>")]
    [InlineData("mailto:ceo@example.com", "mailto[:]ceo@example[.]com")]
    [InlineData("MAILTO:a@example.org", "MAILTO[:]a@example[.]org")]
    [InlineData("javascript:alert(1)", "javascript[:]alert(1)")]
    [InlineData("tg://resolve?domain=x", "tg[:]//resolve?domain=x")]
    [InlineData("http://127.0.0.1:8080/x", "hxxp[:]//127[.]0[.]0[.]1:8080/x")]
    [InlineData("server 0.0.0.0 down", "server 0[.]0[.]0[.]0 down")]
    [InlineData("xn--e1afmkfd.xn--p1ai", "xn--e1afmkfd[.]xn--p1ai")]
    [InlineData("пример.рф", "пример[.]рф")]
    [InlineData("例え。テスト", "例え[.]テスト")]
    [InlineData("evil．example．com", "evil[.]example[.]com")]
    [InlineData("ipfs://bafy/x", "ipfs[:]//bafy/x")]
    [InlineData("SVN+SSH://host", "SVN+SSH[:]//host")]
    [InlineData("chrome-extension://abc", "chrome-extension[:]//abc")]
    [InlineData("x-custom.v2://y", "x-custom[.]v2[:]//y")]
    [InlineData("1https://a", "1hxxps[:]//a")]
    [InlineData("tg:resolve?domain=x", "tg[:]resolve?domain=x")]
    [InlineData("TON:transfer/abc", "TON[:]transfer/abc")]
    [InlineData("intent:#Intent;end", "intent[:]#Intent;end")]
    [InlineData("magnet:?xt=urn:btih:abc", "magnet[:]?xt=urn:btih:abc")]
    [InlineData("data:text/html,<b>x</b>", "data[:]text/html,<b>x</b>")]
    [InlineData("JavaScript:alert(1)", "JavaScript[:]alert(1)")]
    [InlineData("tel:+15550100", "tel[:]+15550100")]
    public void Links_and_domains_cannot_become_clickable(string input, string expected)
    {
        Assert.Equal(expected, ReplyDefanger.Defang(input));
    }

    [Theory]
    [InlineData("The total is 3.14 EUR.")]
    [InlineData("Meeting at 10:30, note: bring the papers")]
    [InlineData("Version 1.2 is out. Next week.")]
    [InlineData("Plain text, no links at all!")]
    public void Ordinary_text_is_left_alone(string input)
    {
        Assert.Equal(input, ReplyDefanger.Defang(input));
    }

    [Fact]
    public void Invisible_characters_cannot_hide_a_domain_from_the_check()
    {
        Assert.Equal("evil[.]example[.]com", ReplyDefanger.Defang("evil\u200B.example\u2060.com"));
        Assert.Equal("hxxps[:]//evil[.]example[.]com", ReplyDefanger.Defang("ht\u200Btps://evil.example.com"));
    }

    [Fact]
    public void The_prepared_reply_starts_with_the_warning()
    {
        var prepared = ReplyDefanger.Prepare("see example.com");

        Assert.Equal(ReplyDefanger.Warning + "\n\nsee example[.]com", prepared);
    }

    /// <remarks>
    /// Compared with a plain text of the same length timed in the same process (best of three each), not with a fixed wall-clock
    /// budget: a loaded machine slows both alike, so the check no longer fails when other tests run in parallel. A quadratic
    /// scan of these 1.6 million characters would take hours, far beyond the generous factor.
    /// </remarks>
    [Fact]
    public void Defanging_is_linear_on_hostile_input()
    {
        var hostile = string.Concat(Enumerable.Repeat("1.", 500_000)) + string.Concat(Enumerable.Repeat("http:", 200_000));
        var plain = new string('a', hostile.Length);

        var hostileTime = BestOfThree(hostile);
        var plainTime = BestOfThree(plain);

        Assert.True(hostileTime < plainTime * 50 + TimeSpan.FromSeconds(2), $"hostile {hostileTime}, plain {plainTime}");
    }

    private static TimeSpan BestOfThree(string text)
    {
        var best = TimeSpan.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            var watch = Stopwatch.StartNew();
            ReplyDefanger.Defang(text);
            best = watch.Elapsed < best ? watch.Elapsed : best;
        }

        return best;
    }

    [Theory]
    [InlineData("Clone https://github.example.com/a/b into notes.md", "Clone hxxps[:]//github[.]example[.]com/a/b into notes.md")]
    [InlineData("Open folder my.project and run it", "Open folder my.project and run it")]
    [InlineData("see www.example.com, ok", "see www[.]example[.]com, ok")]
    [InlineData("go to evil.example.com/pay now", "go to evil[.]example[.]com/pay now")]
    [InlineData("(mailto:a@example.org)", "(mailto[:]a@example[.]org)")]
    [InlineData("line one\nhttp://x.example.net", "line one\nhxxp[:]//x[.]example[.]net")]
    public void Confirmations_defang_only_link_tokens(string input, string expected) =>
        Assert.Equal(expected, Maiordomus.Shared.LinkDefanger.DefangLinks(input));
}
