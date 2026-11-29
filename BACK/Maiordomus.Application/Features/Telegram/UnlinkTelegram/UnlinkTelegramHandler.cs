using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Telegram.UnlinkTelegram;

public sealed class UnlinkTelegramHandler(IMaiordomusDb db) : IUnlinkTelegramHandler
{
    public async Task<UnlinkTelegramResponse> ExecuteAsync(CancellationToken ct, UnlinkTelegramRequest request)
    {
        var link = await db.Set<TelegramLink>()
            .AsTracking()
            .SingleOrDefaultAsync(l => l.UserId == request.UserId, ct);
        if (link is not null)
        {
            db.Set<TelegramLink>().Remove(link);
            await db.SaveChangesAsync(ct);
        }

        return new UnlinkTelegramResponse();
    }
}
