using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Security;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Telegram.CreateLinkCode;

public sealed class CreateLinkCodeHandler(IMaiordomusDb db, ISecretGenerator secrets, TimeProvider time) : ICreateLinkCodeHandler
{
    /// <summary>Long enough to open Telegram and press Start, short enough that a leaked code is soon useless.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    public async Task<CreateLinkCodeResponse> ExecuteAsync(CancellationToken ct, CreateLinkCodeRequest request)
    {
        // Only the newest code of a user is live, so a code shown earlier on another screen stops working.
        var unused = await db.Set<TelegramLinkCode>()
            .AsTracking()
            .Where(c => c.UserId == request.UserId && c.UsedAt == null)
            .ToListAsync(ct);
        db.Set<TelegramLinkCode>().RemoveRange(unused);

        var now = time.GetUtcNow();
        // The invitation alphabet has no look-alike characters and fits a Telegram deep-link start parameter.
        var code = secrets.NewInvitationCode();
        var row = new TelegramLinkCode
        {
            Id = Guid.CreateVersion7(now),
            UserId = request.UserId,
            CodeHash = TokenHash.Sha256(TelegramLinkCodes.Normalize(code)),
            CreatedAt = now,
            ExpiresAt = now + Lifetime
        };
        db.Set<TelegramLinkCode>().Add(row);
        await db.SaveChangesAsync(ct);

        return new CreateLinkCodeResponse(code, row.ExpiresAt);
    }
}
