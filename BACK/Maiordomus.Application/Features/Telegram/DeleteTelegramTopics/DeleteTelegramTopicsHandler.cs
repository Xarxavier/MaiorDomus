using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Telegram.DeleteTelegramTopics;

public sealed class DeleteTelegramTopicsHandler(IMaiordomusDb db) : IDeleteTelegramTopicsHandler
{
    public async Task<DeleteTelegramTopicsResponse> ExecuteAsync(CancellationToken ct, DeleteTelegramTopicsRequest request)
    {
        var rows = await db.Set<TelegramTopic>().AsTracking().Where(t => t.UserId == request.UserId).ToListAsync(ct);
        if (request.Key is { } key)
        {
            var normalized = WorkspaceProjects.NormalizeKey(key);
            rows = [.. rows.Where(t => WorkspaceProjects.NormalizeKey(t.Key) == normalized && (request.ThreadId is null || t.ThreadId == request.ThreadId))];
        }

        if (rows.Count == 0)
        {
            return new DeleteTelegramTopicsResponse(0);
        }

        db.Set<TelegramTopic>().RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        return new DeleteTelegramTopicsResponse(rows.Count);
    }
}
