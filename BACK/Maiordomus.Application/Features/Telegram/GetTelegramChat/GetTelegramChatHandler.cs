using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Telegram.GetTelegramChat;

public sealed class GetTelegramChatHandler(IMaiordomusDb db) : IGetTelegramChatHandler
{
    public async Task<GetTelegramChatResponse> ExecuteAsync(CancellationToken ct, GetTelegramChatRequest request) =>
        new(await db.Set<TelegramLink>()
            .Where(l => l.UserId == request.UserId)
            .Select(l => (long?)l.ChatId)
            .SingleOrDefaultAsync(ct));
}
