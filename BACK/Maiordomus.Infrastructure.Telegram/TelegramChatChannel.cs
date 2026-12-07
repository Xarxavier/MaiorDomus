using System.Globalization;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Features.Conversations;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>Delivers agent replies and server notices to Telegram chats, split to the message size limit.</summary>
/// <remarks>In topic mode the assistant's replies and notices go to the user's assistant topic.</remarks>
public sealed class TelegramChatChannel(
    ITelegramApi telegram,
    ILogger<TelegramChatChannel> logger,
    TelegramTopics? topics = null,
    TelegramWorkingIndicator? working = null) : IChatChannel
{
    public string Name => ConversationChannels.Telegram;

    public async Task<bool> SendAsync(string externalChatId, string text, CancellationToken ct)
    {
        if (!TryParseChatId(externalChatId, out var chatId))
        {
            logger.LogWarning("Refused to send to a malformed Telegram chat id.");
            return false;
        }

        try
        {
            if (topics is not null && await topics.EnabledAsync(ct) && await topics.TrySendToAssistantAsync(chatId, text, ct))
            {
                return true;
            }

            foreach (var chunk in TelegramText.Split(text))
            {
                await telegram.SendMessageAsync(chatId, chunk, ct);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // An HTTP timeout surfaces as a cancellation without ct cancelled: a failure like any other, never thrown.
            // The exception carries no message text: the Bot API error describes the request, not its body.
            logger.LogWarning(ex, "Sending to Telegram chat {ChatId} failed.", chatId);
            return false;
        }
    }

    /// <summary>
    /// Inbound messages are stored as <c>&lt;chatId&gt;:&lt;messageId&gt;</c> (Telegram message ids are unique
    /// per chat only). The chat part must be <paramref name="externalChatId"/>, so a reaction never lands in
    /// another chat than the conversation's.
    /// </summary>
    public async Task<bool> ReactAsync(string externalChatId, string channelMessageId, string emoji, CancellationToken ct)
    {
        var prefix = externalChatId + ":";
        if (!TryParseChatId(externalChatId, out var chatId)
            || !channelMessageId.StartsWith(prefix, StringComparison.Ordinal)
            || !int.TryParse(channelMessageId.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var messageId))
        {
            logger.LogWarning("Refused to react on a malformed Telegram message id.");
            return false;
        }

        try
        {
            await telegram.SetReactionAsync(chatId, messageId, emoji, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Reacting on Telegram message {MessageId} in chat {ChatId} failed.", messageId, chatId);
            return false;
        }
    }

    public Task ShowWorkingAsync(Guid userId, Guid promptId, string externalChatId, bool canStop, CancellationToken ct)
    {
        if (working is not null && TryParseChatId(externalChatId, out var chatId))
        {
            working.Start(userId, chatId, promptId, canStop);
        }

        return Task.CompletedTask;
    }

    public async Task ShowProgressAsync(string externalChatId, Guid promptId, string label, CancellationToken ct)
    {
        if (working is not null && TryParseChatId(externalChatId, out var chatId))
        {
            await working.ShowProgressAsync(chatId, promptId, label);
        }
    }

    public async Task StopWorkingAsync(string externalChatId, Guid promptId, CancellationToken ct)
    {
        if (working is not null && TryParseChatId(externalChatId, out var chatId))
        {
            await working.StopAsync(chatId, promptId);
        }
    }

    private static bool TryParseChatId(string externalChatId, out long chatId) =>
        long.TryParse(externalChatId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out chatId);
}
