using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Tokens.RevokeToken;

public sealed class RevokeTokenHandler(IMaiordomusDb db, TimeProvider time) : IRevokeTokenHandler
{
    public async Task<RevokeTokenResponse> ExecuteAsync(CancellationToken ct, RevokeTokenRequest request)
    {
        var token = await db.Set<PersonalAccessToken>()
            .AsTracking()
            .SingleOrDefaultAsync(t => t.Id == request.TokenId && t.UserId == request.UserId && t.RevokedAt == null, ct)
            ?? throw new NotFoundException(ErrorCodes.TokenNotFound);

        token.RevokedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return new RevokeTokenResponse();
    }
}
