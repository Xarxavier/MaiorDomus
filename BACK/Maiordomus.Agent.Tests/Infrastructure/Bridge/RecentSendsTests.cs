using Maiordomus.Agent.Infrastructure.Bridge;
using Microsoft.Extensions.Time.Testing;

namespace Maiordomus.Agent.Tests.Infrastructure.Bridge;

public class RecentSendsTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero));
    private readonly RecentSends _recent;

    public RecentSendsTests()
    {
        _recent = new RecentSends(_time);
    }

    private static string LongPaste() => string.Join("\n", Enumerable.Range(0, 900).Select(i => $"line {i} of the paste"));

    [Fact]
    public void A_sent_text_matches_whatever_its_whitespace_and_line_endings_only_in_its_own_tab()
    {
        _recent.Remember("1-1", "fix the\r\nlogin   bug\t");

        Assert.False(_recent.TryConsume("1-2", "fix the\nlogin bug", truncated: false));
        Assert.False(_recent.TryConsume("1-1", "fix the login", truncated: false));
        Assert.True(_recent.TryConsume("1-1", "fix the\nlogin bug", truncated: false));
    }

    [Fact]
    public void A_match_is_consumed_so_the_same_text_typed_later_is_not_taken_for_the_chat_one()
    {
        _recent.Remember("1-1", "run the tests");

        Assert.True(_recent.TryConsume("1-1", "run the tests", truncated: false));
        Assert.False(_recent.TryConsume("1-1", "run the tests", truncated: false));
    }

    [Theory]
    [InlineData(4000, "")]
    [InlineData(3999, "…")]
    [InlineData(3997, "...")]
    public void A_cut_prompt_matches_a_long_sent_text_at_the_terminals_cut_points(int codePoints, string ellipsis)
    {
        var paste = LongPaste();
        _recent.Remember("1-1", paste);

        Assert.False(_recent.TryConsume("1-1", paste[..3990], truncated: true));
        Assert.False(_recent.TryConsume("1-1", paste[..codePoints] + ellipsis, truncated: false));
        Assert.True(_recent.TryConsume("1-1", paste[..codePoints].Replace("\n", "\r\n", StringComparison.Ordinal) + ellipsis, truncated: true));
    }

    [Fact]
    public void A_short_text_keeps_no_cut_hashes_and_a_cut_prompt_never_matches_it()
    {
        _recent.Remember("1-1", "short text");

        Assert.False(_recent.TryConsume("1-1", "short", truncated: true));
        Assert.True(_recent.TryConsume("1-1", "short text", truncated: true));
    }

    [Fact]
    public void A_text_is_kept_for_a_turn_longer_than_the_window_then_ages_once_the_tab_is_idle()
    {
        _recent.Remember("1-1", "first");
        _recent.Remember("1-1", "second");
        _recent.SetBusy("1-1", busy: true);
        _time.Advance(RecentSends.Window * 3);

        Assert.True(_recent.TryConsume("1-1", "first", truncated: false));

        _recent.SetBusy("1-1", busy: false);
        _time.Advance(RecentSends.Window - TimeSpan.FromSeconds(1));
        Assert.Equal(1, _recent.Count("1-1"));
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.False(_recent.TryConsume("1-1", "second", truncated: false));
    }

    [Fact]
    public void A_text_queued_while_the_tab_already_works_is_kept_for_that_turn()
    {
        _recent.SetBusy("1-1", busy: true);
        _recent.Remember("1-1", "queued");
        _time.Advance(RecentSends.Window * 2);

        Assert.True(_recent.TryConsume("1-1", "queued", truncated: false));
    }

    [Fact]
    public void Idle_texts_go_after_the_window_and_beyond_the_last_ten()
    {
        _recent.Remember("1-1", "old text");
        _time.Advance(RecentSends.Window + TimeSpan.FromSeconds(1));
        Assert.False(_recent.TryConsume("1-1", "old text", truncated: false));

        for (var i = 0; i <= RecentSends.MaxPerTab; i++)
        {
            _recent.Remember("1-1", $"text {i}");
        }

        Assert.Equal(RecentSends.MaxPerTab, _recent.Count("1-1"));
        Assert.False(_recent.TryConsume("1-1", "text 0", truncated: false));
        Assert.True(_recent.TryConsume("1-1", $"text {RecentSends.MaxPerTab}", truncated: false));
    }

    [Fact]
    public void At_most_the_tab_limit_is_kept_the_least_recently_used_going_first()
    {
        for (var i = 0; i <= RecentSends.MaxTabs; i++)
        {
            _recent.Remember($"tab-{i}", "hello");
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }

        Assert.Equal(0, _recent.Count("tab-0"));
        Assert.Equal(1, _recent.Count("tab-1"));
        Assert.Equal(1, _recent.Count($"tab-{RecentSends.MaxTabs}"));
    }

    [Fact]
    public void Prompts_count_unicode_code_points_not_utf16_units()
    {
        var emoji = string.Concat(Enumerable.Repeat("😀", BridgeRules.MaxPromptLength));

        Assert.Equal(emoji, BridgeRules.CleanPrompt(emoji));
        Assert.Null(BridgeRules.CleanPrompt(emoji + "a"));
    }
}
