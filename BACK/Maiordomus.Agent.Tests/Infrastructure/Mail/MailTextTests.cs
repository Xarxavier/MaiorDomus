using System.Diagnostics;
using Maiordomus.Agent.Infrastructure.Mail;

namespace Maiordomus.Agent.Tests.Infrastructure.Mail;

public class MailTextTests
{
    private const int TwoMegabytes = 2 * 1024 * 1024;

    public static TheoryData<string> Pathological => new()
    {
        "unclosed-head",
        "unclosed-comment",
        "angle-brackets",
        "nested-tags",
        "unclosed-script",
        "entity-soup",
    };

    private static string Build(string kind) => kind switch
    {
        "unclosed-head" => "<head>" + new string('a', TwoMegabytes),
        "unclosed-comment" => "<!--" + new string('-', TwoMegabytes),
        "angle-brackets" => new string('<', TwoMegabytes),
        "nested-tags" => string.Concat(Enumerable.Repeat("<div><p>", TwoMegabytes / 8)),
        "unclosed-script" => "<script>" + string.Concat(Enumerable.Repeat("</scrip", TwoMegabytes / 7)),
        _ => string.Concat(Enumerable.Repeat("&am", TwoMegabytes / 3)),
    };

    [Theory]
    [MemberData(nameof(Pathological))]
    public void Two_megabytes_of_hostile_html_convert_quickly(string kind)
    {
        var html = Build(kind);

        var watch = Stopwatch.StartNew();
        var text = MailText.HtmlToText(html);
        MailText.Cap(MailText.StripInvisible(text), MailToolCatalog.MaxBodyChars);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{kind} took {watch.Elapsed}");
    }

    [Fact]
    public void The_plain_text_helpers_are_linear_on_huge_input()
    {
        var text = string.Concat(Enumerable.Repeat(" \r\n\t\u200B�\uD800x", TwoMegabytes / 8));

        var watch = Stopwatch.StartNew();
        MailText.Normalize(text);
        MailText.Snippet(text, 160);
        MailText.StripInvisible(text);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Fact]
    public void Html_becomes_readable_text_without_scripts_or_styles()
    {
        var text = MailText.HtmlToText("<html><head><style>p{color:red}</style><title>T</title></head><body><p>Hello&nbsp;<b>Ana</b></p><script>steal()</script><p>Bye &amp; thanks</p></body></html>");

        Assert.Contains("Hello", text);
        Assert.Contains("Ana", text);
        Assert.Contains("Bye & thanks", text);
        Assert.DoesNotContain("steal", text);
        Assert.DoesNotContain("color", text);
        Assert.DoesNotContain("<", text);
    }

    [Fact]
    public void Absurdly_nested_html_still_becomes_text()
    {
        var html = string.Concat(Enumerable.Repeat("<div>", 100_000)) + "deep &amp; hidden" + string.Concat(Enumerable.Repeat("</div>", 100_000));

        Assert.Equal("deep & hidden", MailText.HtmlToText(html));
    }

    [Fact]
    public void Normalize_folds_blank_lines_and_trailing_spaces()
    {
        Assert.Equal("a\n\nb c\nd", MailText.Normalize("  a  \r\n\r\n\r\n\r\nb \t c   \rd\n\n"));
    }

    [Fact]
    public void Invisible_and_control_characters_are_removed_but_line_breaks_stay()
    {
        var hiddenTag = char.ConvertFromUtf32(0xE0041);
        var input = "a\u200Bb\u202Ec\u0007d" + hiddenTag + "e\uFEFF\nf\tg\uD800h";

        Assert.Equal("abcde\nf\tgh", MailText.StripInvisible(input));
    }

    [Fact]
    public void A_real_replacement_character_is_kept()
    {
        Assert.Equal("a�b", MailText.StripInvisible("a�b"));
    }

    [Fact]
    public void Snippet_is_one_capped_line()
    {
        Assert.Equal("one two three", MailText.Snippet("  one\r\n two \t three ", 50));
        Assert.Equal("abcde...", MailText.Snippet("abcdefghij", 5));
    }
}
