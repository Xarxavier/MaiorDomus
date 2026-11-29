using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;

public sealed class ReceiveInboundMessageHandler(IMaiordomusDb db, TimeProvider time) : IReceiveInboundMessageHandler
{
    public async Task<ReceiveInboundMessageResponse> ExecuteAsync(CancellationToken ct, ReceiveInboundMessageRequest request)
    {
        var now = time.GetUtcNow();
        var conversation = await db.Set<Conversation>()
            .AsTracking()
            .SingleOrDefaultAsync(c => c.UserId == request.UserId && c.Channel == request.Channel, ct);

        if (conversation is not null)
        {
            // Channels re-deliver updates (polling restarts, retries); the same message must not run twice.
            var existing = await db.Set<ConversationMessage>()
                .Where(m => m.ConversationId == conversation.Id && m.ChannelMessageId == request.ChannelMessageId)
                .Select(m => (Guid?)m.Id)
                .SingleOrDefaultAsync(ct);
            if (existing is { } existingId)
            {
                return new ReceiveInboundMessageResponse(existingId, conversation.Id, Duplicate: true);
            }

            conversation.ExternalChatId = request.ExternalChatId;
            conversation.UpdatedAt = now;
        }
        else
        {
            conversation = new Conversation
            {
                Id = Guid.CreateVersion7(now),
                UserId = request.UserId,
                Channel = request.Channel,
                ExternalChatId = request.ExternalChatId,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Set<Conversation>().Add(conversation);
        }

        var message = new ConversationMessage
        {
            Id = Guid.CreateVersion7(now),
            ConversationId = conversation.Id,
            UserId = request.UserId,
            Direction = ConversationMessageDirection.Inbound,
            ChannelMessageId = request.ChannelMessageId,
            Text = request.Text,
            Status = ConversationMessageStatus.Pending,
            CreatedAt = now
        };
        db.Set<ConversationMessage>().Add(message);
        await db.SaveChangesAsync(ct);

        return new ReceiveInboundMessageResponse(message.Id, conversation.Id, Duplicate: false);
    }
}
