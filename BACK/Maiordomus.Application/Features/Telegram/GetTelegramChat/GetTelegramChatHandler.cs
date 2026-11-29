using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Telegram.GetTelegramChat;

public sealed class GetTelegramChatHandler(IMaiordomusDb db) : IGetTelegramChatHandler
{
    public async Task<GetTelegramChatResponse> ExecuteAsync(CancellationToken ct, GetTelegramChatRequest request) =>
        await db.Set<TelegramLink>()
            .Where(l => l.UserId == request.UserId)
            .Select(l => new GetTelegramChatResponse(l.ChatId, l.DashboardMessageId))
            .SingleOrDefaultAsync(ct)
        ?? new GetTelegramChatResponse(null);
}
