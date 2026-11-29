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
}

/// <summary>One entry of the bot's command menu: <see cref="Command"/> without the slash.</summary>
public sealed record TelegramCommand(string Command, string Description);

/// <summary>An inline button; <see cref="Data"/> comes back in the callback query (at most 64 bytes).</summary>
public sealed record TelegramButton(string Text, string Data);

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
