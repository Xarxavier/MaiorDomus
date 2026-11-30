using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Telegram.GetTelegramTopics;

public sealed class GetTelegramTopicsHandler(IMaiordomusDb db) : IGetTelegramTopicsHandler
{
    public async Task<GetTelegramTopicsResponse> ExecuteAsync(CancellationToken ct, GetTelegramTopicsRequest request) =>
        new(await db.Set<TelegramTopic>()
            .Where(t => t.UserId == request.UserId && t.ChatId == request.ChatId)
            .OrderBy(t => t.CreatedAt)
            .Select(t => new TelegramTopicItem(t.Key, t.ThreadId, t.Title, t.Machine, t.TabId))
            .ToListAsync(ct));
}
