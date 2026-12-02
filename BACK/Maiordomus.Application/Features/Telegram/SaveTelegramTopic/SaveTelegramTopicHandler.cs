using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Telegram.SaveTelegramTopic;

public sealed class SaveTelegramTopicHandler(IMaiordomusDb db, TimeProvider time) : ISaveTelegramTopicHandler
{
    public async Task<SaveTelegramTopicResponse> ExecuteAsync(CancellationToken ct, SaveTelegramTopicRequest request)
    {
        // The link may have moved to another chat meanwhile: a topic is never stored for a chat that no longer speaks for the user.
        if (!await db.Set<TelegramLink>().AnyAsync(l => l.UserId == request.UserId && l.ChatId == request.ChatId, ct))
        {
            return new SaveTelegramTopicResponse(false);
        }

        // One row per normalized key (the unique index of 0.0.11), so a key reported in another case or remote form finds it.
        var key = WorkspaceProjects.NormalizeKey(request.Key);
        var now = time.GetUtcNow();
        var topic = await db.Set<TelegramTopic>().AsTracking()
            .SingleOrDefaultAsync(t => t.UserId == request.UserId && t.Key == key, ct);
        if (topic is null)
        {
            topic = new TelegramTopic { UserId = request.UserId, Key = key, CreatedAt = now };
            db.Set<TelegramTopic>().Add(topic);
        }

        topic.ChatId = request.ChatId;
        topic.ThreadId = request.ThreadId;
        topic.Title = request.Title;
        topic.Machine = request.Machine;
        topic.TabId = request.TabId;
        topic.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return new SaveTelegramTopicResponse(true);
    }
}
