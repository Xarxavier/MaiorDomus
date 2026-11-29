using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Telegram.SetDashboardMessage;

public sealed class SetDashboardMessageHandler(IMaiordomusDb db) : ISetDashboardMessageHandler
{
    public async Task<SetDashboardMessageResponse> ExecuteAsync(CancellationToken ct, SetDashboardMessageRequest request)
    {
        // Kept on the link row: relinking deletes the row, so a dashboard id never follows the user into another chat.
        var link = await db.Set<TelegramLink>()
            .AsTracking()
            .SingleOrDefaultAsync(l => l.UserId == request.UserId && l.ChatId == request.ChatId, ct);
        if (link is null)
        {
            return new SetDashboardMessageResponse(false);
        }

        link.DashboardMessageId = request.MessageId;
        await db.SaveChangesAsync(ct);
        return new SetDashboardMessageResponse(true);
    }
}
