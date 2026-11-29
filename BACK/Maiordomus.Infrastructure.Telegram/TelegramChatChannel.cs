using System.Globalization;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Features.Conversations;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>Delivers agent replies and server notices to Telegram chats, split to the message size limit.</summary>
public sealed class TelegramChatChannel(ITelegramApi telegram, ILogger<TelegramChatChannel> logger) : IChatChannel
{
    public string Name => ConversationChannels.Telegram;

    public async Task<bool> SendAsync(string externalChatId, string text, CancellationToken ct)
    {
        if (!long.TryParse(externalChatId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var chatId))
        {
            logger.LogWarning("Refused to send to a malformed Telegram chat id.");
            return false;
        }

        try
        {
            foreach (var chunk in TelegramText.Split(text))
            {
                await telegram.SendMessageAsync(chatId, chunk, ct);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The exception carries no message text: the Bot API error describes the request, not its body.
            logger.LogWarning(ex, "Sending to Telegram chat {ChatId} failed.", chatId);
            return false;
        }
    }
}
