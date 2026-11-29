using System.Globalization;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// A message the bot received. <see cref="Text"/> is null for anything that is not text (photos, stickers...).
/// <see cref="IsPrivateChat"/> is false for groups, supergroups and channels, where anyone in the chat could
/// speak for the linked user.
/// </summary>
public sealed record TelegramIncomingMessage(long ChatId, int MessageId, string? Text, bool IsPrivateChat);

/// <summary>
/// The bot's behavior for one incoming message. Chat text is untrusted: it is stored and relayed but
/// never logged, and a chat that is not linked to a user, or is not a private chat, gets one fixed reply
/// and reaches nothing else.
/// </summary>
public sealed class TelegramUpdateHandler(
    IResolveTelegramChatHandler resolveChat,
    ILinkTelegramChatHandler linkChat,
    IReceiveInboundMessageHandler receiveMessage,
    IResetConversationHandler resetConversation,
    IAgentRelay relay,
    ITelegramApi telegram,
    IOptions<AppOptions> appOptions,
    ILogger<TelegramUpdateHandler> logger)
{
    public async Task HandleAsync(TelegramIncomingMessage message, CancellationToken ct)
    {
        if (!message.IsPrivateChat)
        {
            // In a group anyone could send "/start <code>" or speak for a linked user, so nothing from a
            // non-private chat is trusted: one fixed reply, no linking, no lookup, no relay.
            logger.LogInformation("Ignored a Telegram message from non-private chat {ChatId}.", message.ChatId);
            await ReplyAsync(message, TelegramBotTexts.PrivateChatOnly, ct);
            return;
        }

        var publicBaseUrl = appOptions.Value.PublicBaseUrl;
        var (command, argument) = ParseCommand(message.Text);

        if (command == "/start" && argument is not null)
        {
            var linked = await linkChat.ExecuteAsync(ct, new LinkTelegramChatRequest(message.ChatId, argument));
            logger.LogInformation("Telegram link attempt from chat {ChatId}: {Outcome}.", message.ChatId, linked.Linked ? "linked" : "rejected");
            await ReplyAsync(message, linked.Linked ? TelegramBotTexts.Linked : TelegramBotTexts.InvalidLinkCode(publicBaseUrl), ct);
            return;
        }

        var userId = (await resolveChat.ExecuteAsync(ct, new ResolveTelegramChatRequest(message.ChatId))).UserId;
        if (userId is not { } user)
        {
            await ReplyAsync(message, TelegramBotTexts.NotLinked(publicBaseUrl), ct);
            return;
        }

        switch (command)
        {
            case null when message.Text is null:
                await ReplyAsync(message, TelegramBotTexts.OnlyText, ct);
                return;
            case null:
                await RelayAsync(user, message, message.Text, ct);
                return;
            case "/new":
                var reset = await resetConversation.ExecuteAsync(ct, new ResetConversationRequest(user, ConversationChannels.Telegram));
                if (reset.ConversationId is { } conversationId)
                {
                    await relay.ResetAsync(user, conversationId, ct);
                }

                await ReplyAsync(message, TelegramBotTexts.NewConversation, ct);
                return;
            case "/status":
                await ReplyAsync(message, TelegramBotTexts.Status(relay.GetPresence(user)), ct);
                return;
            default:
                await ReplyAsync(message, TelegramBotTexts.Help, ct);
                return;
        }
    }

    private async Task RelayAsync(Guid user, TelegramIncomingMessage message, string text, CancellationToken ct)
    {
        var chatId = message.ChatId.ToString(CultureInfo.InvariantCulture);
        // Telegram message ids are unique per chat only, so the chat id makes them unique per channel.
        var received = await receiveMessage.ExecuteAsync(ct, new ReceiveInboundMessageRequest(
            user, ConversationChannels.Telegram, chatId, $"{chatId}:{message.MessageId}", text));
        if (received.Duplicate)
        {
            logger.LogInformation("Ignored a repeated Telegram message {MessageId} from chat {ChatId}.", message.MessageId, message.ChatId);
            return;
        }

        if (!await relay.PromptQueuedAsync(user, ct))
        {
            await ReplyAsync(message, TelegramBotTexts.Offline, ct);
        }
    }

    private Task ReplyAsync(TelegramIncomingMessage message, string text, CancellationToken ct) =>
        telegram.SendMessageAsync(message.ChatId, text, ct);

    /// <summary>
    /// "/cmd@BotName arg" → ("/cmd", "arg"). Plain text yields no command. The argument is null when empty.
    /// </summary>
    private static (string? Command, string? Argument) ParseCommand(string? text)
    {
        var trimmed = text?.Trim();
        if (trimmed is null || !trimmed.StartsWith('/'))
        {
            return (null, null);
        }

        var space = trimmed.IndexOfAny([' ', '\n', '\t']);
        var head = space < 0 ? trimmed : trimmed[..space];
        var argument = space < 0 ? null : trimmed[(space + 1)..].Trim();
        var mention = head.IndexOf('@');
        var command = (mention < 0 ? head : head[..mention]).ToLowerInvariant();
        return (command, string.IsNullOrEmpty(argument) ? null : argument);
    }
}
