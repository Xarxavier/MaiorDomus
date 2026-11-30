using Maiordomus.Infrastructure.Telegram;

namespace Maiordomus.Application.Tests.Features.Telegram;

public class TelegramTextTests
{
    [Fact]
    public void Short_text_is_sent_as_one_message()
    {
        Assert.Equal(["hello"], TelegramText.Split("hello"));
    }

    [Fact]
    public void Text_over_the_limit_is_split_into_chunks_that_fit_and_keep_every_character()
    {
        var text = new string('a', TelegramText.MaxLength * 2 + 10);

        var chunks = TelegramText.Split(text);

        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, c => Assert.InRange(c.Length, 1, TelegramText.MaxLength));
        Assert.Equal(text, string.Concat(chunks));
    }

    [Fact]
    public void Splits_prefer_a_line_break()
    {
        var first = new string('a', TelegramText.MaxLength - 100);
        var second = new string('b', 200);

        var chunks = TelegramText.Split(first + "\n" + second);

        Assert.Equal([first + "\n", second], chunks);
    }

    [Fact]
    public void A_split_never_breaks_a_surrogate_pair()
    {
        var text = new string('a', TelegramText.MaxLength - 1) + "\U0001F600" + "tail";

        var chunks = TelegramText.Split(text);

        Assert.Equal(new string('a', TelegramText.MaxLength - 1), chunks[0]);
        Assert.Equal(text, string.Concat(chunks));
    }

    [Fact]
    public void Empty_text_still_sends_something_visible()
    {
        Assert.Equal([TelegramText.EmptyReply], TelegramText.Split("  "));
    }

    [Fact]
    public void Keep_end_leaves_a_message_that_fits_untouched()
    {
        Assert.Equal("Last:\nhello", TelegramText.KeepEnd("Last:\n", "hello"));
    }

    [Fact]
    public void Keep_end_cuts_the_start_of_a_long_body_marks_it_and_fits_one_message()
    {
        var body = "start-" + new string('x', TelegramText.MaxLength) + "-end";

        var text = TelegramText.KeepEnd("Last:\n", body);

        Assert.Equal(TelegramText.MaxLength, text.Length);
        Assert.StartsWith("Last:\n" + TelegramText.CutMarker, text);
        Assert.EndsWith("x-end", text);
        Assert.DoesNotContain("start-", text);
    }

    [Fact]
    public void Keep_end_never_starts_inside_a_surrogate_pair()
    {
        const string header = "H\n";
        var keep = TelegramText.MaxLength - header.Length - TelegramText.CutMarker.Length;
        // The cut lands between the two halves of the emoji just before the kept part.
        var body = new string('a', 10) + "😀" + new string('b', keep - 1);

        var text = TelegramText.KeepEnd(header, body);

        Assert.True(text.Length <= TelegramText.MaxLength);
        Assert.False(char.IsLowSurrogate(text[header.Length + TelegramText.CutMarker.Length]));
        Assert.EndsWith(new string('b', keep - 1), text);
    }
}
