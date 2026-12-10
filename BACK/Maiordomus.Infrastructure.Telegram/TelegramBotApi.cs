using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>The real Bot API behind the bot's ports, over one shared <see cref="ITelegramBotClient"/>.</summary>
public sealed class TelegramBotApi(ITelegramBotClient client, TimeProvider time, ILogger<TelegramBotApi> logger) : ITelegramApi, ITelegramBotInfo
{
    /// <summary>How long the topic-mode setting read from <c>getMe</c> is trusted; it changes only in BotFather.</summary>
    public static readonly TimeSpan TopicsCacheTime = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _usernameLock = new(1, 1);
    private readonly SemaphoreSlim _topicsLock = new(1, 1);
    private string? _username;
    private (bool Enabled, DateTimeOffset ReadAt)? _topics;

    /// <summary>
    /// Every message and edit goes out without a link preview. A preview makes Telegram's servers fetch the first URL in the
    /// text by themselves, so a reply that quotes an attacker's link (e.g. from an email) would leak whatever the URL carries
    /// without anyone tapping it. Bot messages are chat replies and notices; they lose nothing worth that risk.
    /// </summary>
    public static readonly LinkPreviewOptions NoPreview = new() { IsDisabled = true };

    public bool Enabled => true;

    public Task SendMessageAsync(long chatId, string text, CancellationToken ct) =>
        // No parse mode: agent text is shown as typed and can never break Markdown/HTML parsing.
        client.SendMessage(chatId, text, linkPreviewOptions: NoPreview, cancellationToken: ct);

    public async Task<int> SendMessageAsync(long chatId, string text, TelegramKeyboard keyboard, CancellationToken ct) =>
        (await client.SendMessage(chatId, text, replyMarkup: Markup(keyboard), linkPreviewOptions: NoPreview, cancellationToken: ct)).Id;

    public async Task<TelegramEditResult> EditMessageAsync(long chatId, int messageId, string text, TelegramKeyboard keyboard, CancellationToken ct)
    {
        try
        {
            await client.EditMessageText(chatId, messageId, text, replyMarkup: Markup(keyboard), linkPreviewOptions: NoPreview, cancellationToken: ct);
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

    public async Task<int> SendMessageAsync(long chatId, int? threadId, string text, TelegramKeyboard? keyboard, CancellationToken ct)
    {
        try
        {
            return (await client.SendMessage(chatId, text, replyMarkup: keyboard is null ? null : Markup(keyboard), messageThreadId: threadId,
                linkPreviewOptions: NoPreview, cancellationToken: ct)).Id;
        }
        catch (ApiRequestException ex) when (threadId is not null && IsTopicGone(ex))
        {
            throw new TelegramTopicGoneException("The topic of this message no longer exists.", ex);
        }
    }

    public async Task<int> SendQuotedMessageAsync(long chatId, int? threadId, TelegramQuotedText message, CancellationToken ct)
    {
        // Entities instead of a parse mode: the quoted text is sent as is and can never be read as markup.
        MessageEntity[] quote = [new() { Type = MessageEntityType.Blockquote, Offset = message.QuoteOffset, Length = message.QuoteLength }];
        try
        {
            return (await client.SendMessage(chatId, message.Text, entities: quote, messageThreadId: threadId,
                linkPreviewOptions: NoPreview, cancellationToken: ct)).Id;
        }
        catch (ApiRequestException ex) when (threadId is not null && IsTopicGone(ex))
        {
            throw new TelegramTopicGoneException("The topic of this message no longer exists.", ex);
        }
    }

    public async Task<int> CreateTopicAsync(long chatId, string name, CancellationToken ct) =>
        (await client.CreateForumTopic(chatId, name, cancellationToken: ct)).MessageThreadId;

    public async Task<bool> DeleteTopicAsync(long chatId, int threadId, CancellationToken ct)
    {
        try
        {
            await client.DeleteForumTopic(chatId, threadId, cancellationToken: ct);
            return true;
        }
        catch (ApiRequestException ex) when (IsTopicGone(ex))
        {
            return false;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 429)
        {
            throw new TelegramRateLimitedException(TimeSpan.FromSeconds(ex.Parameters?.RetryAfter ?? 1), ex);
        }
    }

    public async Task<bool> ReopenTopicAsync(long chatId, int threadId, CancellationToken ct)
    {
        try
        {
            await client.ReopenForumTopic(chatId, threadId, cancellationToken: ct);
            return true;
        }
        catch (ApiRequestException ex) when (IsTopicGone(ex))
        {
            return false;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 400 && ex.Message.Contains("TOPIC_NOT_MODIFIED", StringComparison.OrdinalIgnoreCase))
        {
            // Open already.
            return true;
        }
    }

    /// <summary>
    /// The errors Telegram answers for a topic that was deleted (by the user or the bot): "message thread not found",
    /// <c>TOPIC_DELETED</c>, <c>TOPIC_ID_INVALID</c>.
    /// </summary>
    public static bool IsTopicGone(ApiRequestException ex) =>
        ex.ErrorCode == 400 && (ex.Message.Contains("thread not found", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("TOPIC_DELETED", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("TOPIC_ID_INVALID", StringComparison.OrdinalIgnoreCase));

    public async Task<bool> TopicsEnabledAsync(CancellationToken ct)
    {
        if (_topics is { } known && known.ReadAt + TopicsCacheTime > time.GetUtcNow())
        {
            return known.Enabled;
        }

        await _topicsLock.WaitAsync(ct);
        try
        {
            if (_topics is { } again && again.ReadAt + TopicsCacheTime > time.GetUtcNow())
            {
                return again.Enabled;
            }

            var me = await client.GetMe(ct);
            _username ??= me.Username;
            _topics = (me.HasTopicsEnabled, time.GetUtcNow());
            return me.HasTopicsEnabled;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Unreachable Bot API: keep the last known mode, or the classic one-chat mode.
            logger.LogWarning(ex, "Could not read whether topic mode is on for the bot.");
            return _topics?.Enabled ?? false;
        }
        finally
        {
            _topicsLock.Release();
        }
    }

    private static InlineKeyboardMarkup Markup(TelegramKeyboard keyboard) =>
        new(keyboard.Rows.Select(row => row.Select(b =>
            b.Url is { } url ? InlineKeyboardButton.WithUrl(b.Text, url) : InlineKeyboardButton.WithCallbackData(b.Text, b.Data))));

    public Task SendThinkingDraftAsync(long chatId, int? threadId, int draftId, string text, bool canStop, CancellationToken ct) =>
        client.SendMessageDraft(chatId, draftId, text, messageThreadId: threadId, canStop: canStop, cancellationToken: ct);

    public Task SendTypingAsync(long chatId, int? threadId, CancellationToken ct) =>
        client.SendChatAction(chatId, ChatAction.Typing, messageThreadId: threadId, cancellationToken: ct);

    public async Task DownloadFileAsync(string fileId, Stream destination, CancellationToken ct)
    {
        var file = await client.GetFile(fileId, ct);
        if (file.FilePath is not { } path)
        {
            throw new InvalidOperationException("Telegram returned no path for the file.");
        }

        await client.DownloadFile(path, destination, ct);
    }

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
        client.GetUpdates(offset, limit: 100, timeout: (int)longPoll.TotalSeconds, allowedUpdates: [UpdateType.Message, UpdateType.CallbackQuery, UpdateType.StoppedMessageGeneration], cancellationToken: ct);
}

public sealed class DisabledTelegramBotInfo : ITelegramBotInfo
{
    public bool Enabled => false;

    public Task<string?> GetUsernameAsync(CancellationToken ct) => Task.FromResult<string?>(null);
}
