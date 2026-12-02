using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Vault.GetVault;

public sealed class GetVaultHandler(IMaiordomusDb db) : IGetVaultHandler
{
    public async Task<GetVaultResponse> ExecuteAsync(CancellationToken ct, GetVaultRequest request)
    {
        var vault = await db.Set<AgentVault>()
            .Where(v => v.UserId == request.UserId)
            .Select(v => new GetVaultResponse(v.Revision, v.Blob))
            .SingleOrDefaultAsync(ct);
        return vault ?? throw new NotFoundException(ErrorCodes.VaultNotFound);
    }
}
