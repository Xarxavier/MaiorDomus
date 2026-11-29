using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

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

    public async Task<int> SendMessageAsync(long chatId, string text, TelegramKeyboard keyboard, CancellationToken ct) =>
        (await client.SendMessage(chatId, text, replyMarkup: Markup(keyboard), cancellationToken: ct)).Id;

    public async Task<TelegramEditResult> EditMessageAsync(long chatId, int messageId, string text, TelegramKeyboard keyboard, CancellationToken ct)
    {
        try
        {
            await client.EditMessageText(chatId, messageId, text, replyMarkup: Markup(keyboard), cancellationToken: ct);
            return TelegramEditResult.Edited;
        }
        catch (ApiRequestException ex) when (ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
        {
            return TelegramEditResult.NotModified;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 400)
        {
            // "message to edit not found", "message can't be edited": the dashboard has to be sent again.
            logger.LogInformation("A dashboard message in chat {ChatId} can no longer be edited: {Error}", chatId, ex.Message);
            return TelegramEditResult.Gone;
        }
    }

    public Task PinMessageAsync(long chatId, int messageId, CancellationToken ct) =>
        client.PinChatMessage(chatId, messageId, disableNotification: true, cancellationToken: ct);

    public Task AnswerCallbackAsync(string callbackQueryId, string? text, CancellationToken ct) =>
        client.AnswerCallbackQuery(callbackQueryId, text, cancellationToken: ct);

    private static InlineKeyboardMarkup Markup(TelegramKeyboard keyboard) =>
        new(keyboard.Rows.Select(row => row.Select(b => InlineKeyboardButton.WithCallbackData(b.Text, b.Data))));

    public Task SetReactionAsync(long chatId, int messageId, string emoji, CancellationToken ct) =>
        client.SetMessageReaction(chatId, messageId, [new ReactionTypeEmoji { Emoji = emoji }], cancellationToken: ct);

    public Task SetMyCommandsAsync(IReadOnlyList<TelegramCommand> commands, CancellationToken ct) =>
        client.SetMyCommands(commands.Select(c => new BotCommand { Command = c.Command, Description = c.Description }), cancellationToken: ct);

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
        client.GetUpdates(offset, limit: 100, timeout: (int)longPoll.TotalSeconds, allowedUpdates: [UpdateType.Message, UpdateType.CallbackQuery], cancellationToken: ct);
}

public sealed class DisabledTelegramBotInfo : ITelegramBotInfo
{
    public bool Enabled => false;

    public Task<string?> GetUsernameAsync(CancellationToken ct) => Task.FromResult<string?>(null);
}
