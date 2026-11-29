using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>The real Bot API behind the bot's ports, over one shared <see cref="ITelegramBotClient"/>.</summary>
public sealed class TelegramBotApi(ITelegramBotClient client, ILogger<TelegramBotApi> logger) : ITelegramApi, ITelegramBotInfo
{
    private readonly SemaphoreSlim _usernameLock = new(1, 1);
    private string? _username;

    public bool Enabled => true;

    public Task SendMessageAsync(long chatId, string text, CancellationToken ct) =>
        // No parse mode: agent text is shown as typed and can never break Markdown/HTML parsing.
        client.SendMessage(chatId, text, cancellationToken: ct);

    public Task SetReactionAsync(long chatId, int messageId, string emoji, CancellationToken ct) =>
        client.SetMessageReaction(chatId, messageId, [new ReactionTypeEmoji { Emoji = emoji }], cancellationToken: ct);

    public async Task<string?> GetUsernameAsync(CancellationToken ct)
    {
        if (_username is not null)
        {
            return _username;
        }

        await _usernameLock.WaitAsync(ct);
        try
        {
            _username ??= (await client.GetMe(ct)).Username;
            return _username;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the Telegram bot username.");
            return null;
        }
        finally
        {
            _usernameLock.Release();
        }
    }

    public Task<Update[]> GetUpdatesAsync(int offset, TimeSpan longPoll, CancellationToken ct) =>
        client.GetUpdates(offset, limit: 100, timeout: (int)longPoll.TotalSeconds, allowedUpdates: [UpdateType.Message], cancellationToken: ct);
}

public sealed class DisabledTelegramBotInfo : ITelegramBotInfo
{
    public bool Enabled => false;

    public Task<string?> GetUsernameAsync(CancellationToken ct) => Task.FromResult<string?>(null);
}
