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
}
