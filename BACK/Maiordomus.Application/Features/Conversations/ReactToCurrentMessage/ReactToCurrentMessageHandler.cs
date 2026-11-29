using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.ReactToCurrentMessage;

public sealed class ReactToCurrentMessageHandler(IMaiordomusDb db, TimeProvider time, IEnumerable<IChatChannel> channels)
    : IReactToCurrentMessageHandler
{
    /// <summary>
    /// How long after its answer a message can still get a reaction. The tool normally runs during the
    /// turn (message in flight); the window covers a reaction requested right after, and keeps the model
    /// from reacting on stale messages.
    /// </summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(10);

    public async Task<ReactToCurrentMessageResponse> ExecuteAsync(CancellationToken ct, ReactToCurrentMessageRequest request)
    {
        var emoji = ReactionEmojis.Normalize(request.Emoji) ?? throw new BusinessException(ErrorCodes.ReactionEmojiNotAllowed);

        // Every query is scoped to the caller: whatever the chat text says, no other user's message is reachable.
        var inbound = db.Set<ConversationMessage>()
            .Where(m => m.UserId == request.UserId
                && m.Direction == ConversationMessageDirection.Inbound
                && m.ChannelMessageId != null);

        var message = await inbound
            .Where(m => m.Status == ConversationMessageStatus.Delivered)
            .OrderByDescending(m => m.DeliveredAt)
            .FirstOrDefaultAsync(ct);
        if (message is null)
        {
            var since = time.GetUtcNow() - RecentWindow;
            message = await inbound
                .Where(m => m.Status == ConversationMessageStatus.Answered && m.AnsweredAt >= since)
                .OrderByDescending(m => m.AnsweredAt)
                .FirstOrDefaultAsync(ct);
        }

        if (message is null)
        {
            throw new BusinessException(ErrorCodes.ReactionNoMessage);
        }

        var conversation = await db.Set<Conversation>()
            .SingleOrDefaultAsync(c => c.Id == message.ConversationId && c.UserId == request.UserId, ct)
            ?? throw new BusinessException(ErrorCodes.ReactionNoMessage);

        var channel = channels.FirstOrDefault(c => c.Name == conversation.Channel);
        var reacted = channel is not null
            && await channel.ReactAsync(conversation.ExternalChatId, message.ChannelMessageId!, emoji, ct);
        return new ReactToCurrentMessageResponse(emoji, reacted);
    }
}
