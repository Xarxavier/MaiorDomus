namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// The slice of the Bot API the bot logic needs. Kept this small so the logic is tested with a fake
/// instead of the Telegram servers.
/// </summary>
public interface ITelegramApi
{
    /// <summary>Sends one message of at most <see cref="TelegramText.MaxLength"/> characters.</summary>
    Task SendMessageAsync(long chatId, string text, CancellationToken ct);

    /// <summary>Replaces the bot's reaction on a message with one standard emoji (bots may set only one).</summary>
    Task SetReactionAsync(long chatId, int messageId, string emoji, CancellationToken ct);
}

/// <summary>What the Host needs to build deep links.</summary>
public interface ITelegramBotInfo
{
    /// <summary>False when <c>TELEGRAM_BOT_TOKEN</c> is unset: no bot runs and linking is unavailable.</summary>
    bool Enabled { get; }

    /// <summary>The bot's username (for <c>https://t.me/&lt;bot&gt;</c>), or null when disabled or unreachable.</summary>
    Task<string?> GetUsernameAsync(CancellationToken ct);
}
