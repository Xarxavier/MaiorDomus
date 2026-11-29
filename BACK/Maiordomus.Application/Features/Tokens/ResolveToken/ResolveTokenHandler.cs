using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Security;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Tokens.ResolveToken;

public sealed class ResolveTokenHandler(IMaiordomusDb db, TimeProvider time) : IResolveTokenHandler
{
    /// <summary>
    /// last_used_at is for humans deciding which token to revoke; minute precision is plenty, and it
    /// keeps a busy agent from turning every request into a write.
    /// </summary>
    public static readonly TimeSpan LastUsedPrecision = TimeSpan.FromMinutes(1);

    public async Task<ResolveTokenResponse?> ExecuteAsync(CancellationToken ct, ResolveTokenRequest request)
    {
        var raw = request.Token;
        if (raw is null || !AccessTokens.LooksValid(raw))
        {
            return null;
        }

        var hash = TokenHash.Sha256(raw);
        var token = await db.Set<PersonalAccessToken>()
            .AsTracking()
            .SingleOrDefaultAsync(t => t.TokenHash == hash && t.RevokedAt == null, ct);
        if (token is null)
        {
            return null;
        }

        var now = time.GetUtcNow();
        if (token.LastUsedAt is null || now - token.LastUsedAt.Value >= LastUsedPrecision)
        {
            token.LastUsedAt = now;
            await db.SaveChangesAsync(ct);
        }

        return new ResolveTokenResponse(token.UserId, token.Id);
    }
}
