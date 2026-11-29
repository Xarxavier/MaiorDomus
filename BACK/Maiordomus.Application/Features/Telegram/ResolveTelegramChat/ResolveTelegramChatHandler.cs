using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Telegram.ResolveTelegramChat;

public sealed class ResolveTelegramChatHandler(IMaiordomusDb db) : IResolveTelegramChatHandler
{
    public async Task<ResolveTelegramChatResponse> ExecuteAsync(CancellationToken ct, ResolveTelegramChatRequest request) =>
        new(await db.Set<TelegramLink>()
            .Where(l => l.ChatId == request.ChatId)
            .Select(l => (Guid?)l.UserId)
            .SingleOrDefaultAsync(ct));
}
