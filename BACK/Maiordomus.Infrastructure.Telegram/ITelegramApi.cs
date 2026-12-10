namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// The slice of the Bot API the bot logic needs. Kept this small, and in its own types rather than the
/// Bot API library's, so the logic is tested with a fake instead of the Telegram servers.
/// </summary>
public interface ITelegramApi
{
    /// <summary>Sends one message of at most <see cref="TelegramText.MaxLength"/> characters.</summary>
    Task SendMessageAsync(long chatId, string text, CancellationToken ct);

    /// <summary>Sends one message with inline buttons under it; returns its message id.</summary>
    Task<int> SendMessageAsync(long chatId, string text, TelegramKeyboard keyboard, CancellationToken ct);

    /// <summary>Replaces the text and buttons of a message the bot sent.</summary>
    Task<TelegramEditResult> EditMessageAsync(long chatId, int messageId, string text, TelegramKeyboard keyboard, CancellationToken ct);

    /// <summary>Pins a bot message silently, so the dashboard stays at the top of the chat.</summary>
    Task PinMessageAsync(long chatId, int messageId, CancellationToken ct);

    /// <summary>Answers a button press (stops the client's spinner), optionally with a short toast.</summary>
    Task AnswerCallbackAsync(string callbackQueryId, string? text, CancellationToken ct);

    /// <summary>Replaces the bot's reaction on a message with one standard emoji (bots may set only one).</summary>
    Task SetReactionAsync(long chatId, int messageId, string emoji, CancellationToken ct);

    /// <summary>Sets the command menu Telegram clients show for the bot (<c>setMyCommands</c>).</summary>
    Task SetMyCommandsAsync(IReadOnlyList<TelegramCommand> commands, CancellationToken ct);

    /// <summary>
    /// Sends one message into a topic of the chat (<paramref name="threadId"/>; null for the chat itself), with
    /// optional buttons; returns its message id. Throws <see cref="TelegramTopicGoneException"/> when the topic was deleted.
    /// </summary>
    Task<int> SendMessageAsync(long chatId, int? threadId, string text, TelegramKeyboard? keyboard, CancellationToken ct);

    /// <summary>
    /// Sends one plain-text message (no parse mode, no link preview) into a topic of the chat (<paramref name="threadId"/>;
    /// null for the chat itself) with one part shown as a quote (a <c>blockquote</c> entity), so quoted text is never parsed
    /// as formatting. Throws <see cref="TelegramTopicGoneException"/> when the topic was deleted.
    /// </summary>
    Task<int> SendQuotedMessageAsync(long chatId, int? threadId, TelegramQuotedText message, CancellationToken ct);

    /// <summary>Creates a topic in the user's private chat with the bot (<c>createForumTopic</c>); returns its thread id.</summary>
    Task<int> CreateTopicAsync(long chatId, string name, CancellationToken ct);

    /// <summary>
    /// Deletes a topic and all its messages (<c>deleteForumTopic</c>, which works in a private chat with the user). False
    /// when the topic no longer exists. Throws <see cref="TelegramRateLimitedException"/> on flood control.
    /// </summary>
    Task<bool> DeleteTopicAsync(long chatId, int threadId, CancellationToken ct);

    /// <summary>
    /// Reopens a topic of the user's private chat (<c>reopenForumTopic</c>), which also tells whether it still exists:
    /// true when it is open now (reopened, or open already), false when it was deleted.
    /// </summary>
    Task<bool> ReopenTopicAsync(long chatId, int threadId, CancellationToken ct);

    /// <summary>Whether topic mode is on for the bot's private chats (BotFather setting, <c>getMe</c>'s <c>has_topics_enabled</c>).</summary>
    Task<bool> TopicsEnabledAsync(CancellationToken ct);

    /// <summary>
    /// Shows a draft in a private chat (<c>sendMessageDraft</c>), in a topic (<paramref name="threadId"/>) or the chat
    /// itself: Telegram's "Thinking…" placeholder for empty <paramref name="text"/>, else that text. A draft lives about
    /// 30 s and goes away when the bot sends a message; the same non-zero <paramref name="draftId"/> updates it in place.
    /// With <paramref name="canStop"/> it has a Stop button; pressing it removes the draft and sends the bot a
    /// <c>stopped_message_generation</c> update with the draft id.
    /// </summary>
    Task SendThinkingDraftAsync(long chatId, int? threadId, int draftId, string text, bool canStop, CancellationToken ct);

    /// <summary>Shows "typing…" for about 5 s (<c>sendChatAction</c>), in a topic or the chat itself.</summary>
    Task SendTypingAsync(long chatId, int? threadId, CancellationToken ct);

    /// <summary>
    /// Downloads a file a user sent (<c>getFile</c>, then the file itself, at most 20 MB through the Bot API) into
    /// <paramref name="destination"/>, which may refuse to grow past its own cap by throwing.
    /// </summary>
    Task DownloadFileAsync(string fileId, Stream destination, CancellationToken ct);
}

/// <summary>
/// Plain text of at most <see cref="TelegramText.MaxLength"/> characters whose part from <see cref="QuoteOffset"/>, of
/// <see cref="QuoteLength"/> characters (UTF-16 code units, as Telegram counts them), is shown as a quote.
/// </summary>
public sealed record TelegramQuotedText(string Text, int QuoteOffset, int QuoteLength);

/// <summary>The topic a message was sent to no longer exists (the user deleted it).</summary>
public sealed class TelegramTopicGoneException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Telegram's flood control refused a request: it may be repeated after <see cref="RetryAfter"/>.</summary>
public sealed class TelegramRateLimitedException(TimeSpan retryAfter, Exception? inner = null)
    : Exception($"Too many requests; retry after {retryAfter.TotalSeconds:0} s.", inner)
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}

/// <summary>One entry of the bot's command menu: <see cref="Command"/> without the slash.</summary>
public sealed record TelegramCommand(string Command, string Description);

/// <summary>
/// An inline button; <see cref="Data"/> comes back in the callback query (at most 64 bytes). With <see cref="Url"/>
/// the button opens that link instead (a topic of the chat) and carries no data.
/// </summary>
public sealed record TelegramButton(string Text, string Data, string? Url = null);

/// <summary>Rows of inline buttons.</summary>
public sealed record TelegramKeyboard(IReadOnlyList<IReadOnlyList<TelegramButton>> Rows)
{
    public static TelegramKeyboard Empty { get; } = new([]);

    public bool Equals(TelegramKeyboard? other) =>
        other is not null && Rows.Count == other.Rows.Count && Rows.Zip(other.Rows).All(p => p.First.SequenceEqual(p.Second));

    public override int GetHashCode() => Rows.Count;
}

public enum TelegramEditResult
{
    Edited,

    /// <summary>Same text and buttons as before: Telegram refuses the edit, which is fine.</summary>
    NotModified,

    /// <summary>The message is gone (deleted by the user) or can no longer be edited: send a new one.</summary>
    Gone,
}

/// <summary>What the Host needs to build deep links.</summary>
public interface ITelegramBotInfo
{
    /// <summary>False when <c>TELEGRAM_BOT_TOKEN</c> is unset: no bot runs and linking is unavailable.</summary>
    bool Enabled { get; }

    /// <summary>The bot's username (for <c>https://t.me/&lt;bot&gt;</c>), or null when disabled or unreachable.</summary>
    Task<string?> GetUsernameAsync(CancellationToken ct);
}
