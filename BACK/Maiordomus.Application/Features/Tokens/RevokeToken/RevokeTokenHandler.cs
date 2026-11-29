using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Tokens.RevokeToken;

public sealed class RevokeTokenHandler(IMaiordomusDb db, TimeProvider time, IAgentRelay relay) : IRevokeTokenHandler
{
    public async Task<RevokeTokenResponse> ExecuteAsync(CancellationToken ct, RevokeTokenRequest request)
    {
        var token = await db.Set<PersonalAccessToken>()
            .AsTracking()
            .SingleOrDefaultAsync(t => t.Id == request.TokenId && t.UserId == request.UserId && t.RevokedAt == null, ct)
            ?? throw new NotFoundException(ErrorCodes.TokenNotFound);

        token.RevokedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        // After the save: the token no longer authenticates, so the agent cannot simply reconnect with it.
        await relay.DisconnectTokenAsync(token.Id, ct);
        return new RevokeTokenResponse();
    }
}
