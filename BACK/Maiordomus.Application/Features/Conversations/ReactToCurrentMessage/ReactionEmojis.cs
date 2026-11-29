namespace Maiordomus.Application.Features.Conversations.ReactToCurrentMessage;

/// <summary>
/// The standard emoji a bot may react with. Telegram rejects any other emoji (custom and paid reactions
/// are not available to bots), so the list is checked here to give the model a clear error code instead
/// of a silent Bot API failure. Source: the <c>emoji</c> field of <c>ReactionTypeEmoji</c> in the Bot API
/// documentation (https://core.telegram.org/bots/api#reactiontypeemoji). Update it when that list changes.
/// </summary>
public static class ReactionEmojis
{
    private const char VariationSelector16 = '️';

    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.Ordinal)
    {
        "❤", "👍", "👎", "🔥", "🥰", "👏", "😁", "🤔", "🤯", "😱", "🤬", "😢", "🎉", "🤩", "🤮", "💩", "🙏",
        "👌", "🕊", "🤡", "🥱", "🥴", "😍", "🐳", "❤‍🔥", "🌚", "🌭", "💯", "🤣", "⚡", "🍌", "🏆", "💔",
        "🤨", "😐", "🍓", "🍾", "💋", "🖕", "😈", "😴", "😭", "🤓", "👻", "👨‍💻", "👀", "🎃", "🙈", "😇",
        "😨", "🤝", "✍", "🤗", "🫡", "🎅", "🎄", "☃", "💅", "🤪", "🗿", "🆒", "💘", "🙉", "🦄", "😘",
        "💊", "🙊", "😎", "👾", "🤷‍♂", "🤷", "🤷‍♀", "😡"
    };

    /// <summary>
    /// Returns the reaction Telegram accepts for <paramref name="emoji"/>, or null when it is not one.
    /// Keyboards and models usually send the emoji-presentation form (<c>❤️</c> = <c>❤</c> + U+FE0F) while
    /// the Bot API lists the bare form, so the variation selector is dropped before matching.
    /// </summary>
    public static string? Normalize(string? emoji)
    {
        if (string.IsNullOrWhiteSpace(emoji))
        {
            return null;
        }

        var bare = emoji.Trim().Replace(VariationSelector16.ToString(), string.Empty, StringComparison.Ordinal);
        return Allowed.Contains(bare) ? bare : null;
    }
}
