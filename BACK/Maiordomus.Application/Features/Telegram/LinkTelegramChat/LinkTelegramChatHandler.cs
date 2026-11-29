using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Security;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Telegram.LinkTelegramChat;

public sealed class LinkTelegramChatHandler(IMaiordomusDb db, TimeProvider time) : ILinkTelegramChatHandler
{
    public async Task<LinkTelegramChatResponse> ExecuteAsync(CancellationToken ct, LinkTelegramChatRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return new LinkTelegramChatResponse(false);
        }

        var now = time.GetUtcNow();
        var hash = TokenHash.Sha256(TelegramLinkCodes.Normalize(request.Code));
        var code = await db.Set<TelegramLinkCode>()
            .AsTracking()
            .SingleOrDefaultAsync(c => c.CodeHash == hash && c.UsedAt == null && c.ExpiresAt > now, ct);
        if (code is null)
        {
            return new LinkTelegramChatResponse(false);
        }

        await using var transaction = await db.BeginTransactionAsync(ct);
        code.UsedAt = now;

        // Both sides are unique: drop the user's previous chat and whoever this chat spoke for before.
        // Holding a fresh code proves the sender controls the account, so the newest link wins.
        var stale = await db.Set<TelegramLink>()
            .AsTracking()
            .Where(l => l.UserId == code.UserId || l.ChatId == request.ChatId)
            .ToListAsync(ct);
        db.Set<TelegramLink>().RemoveRange(stale);
        await db.SaveChangesAsync(ct);

        db.Set<TelegramLink>().Add(new TelegramLink { UserId = code.UserId, ChatId = request.ChatId, LinkedAt = now });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return new LinkTelegramChatResponse(true);
    }
}
