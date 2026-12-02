using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Vault.SaveVault;

public sealed class SaveVaultHandler(IMaiordomusDb db, TimeProvider time) : ISaveVaultHandler
{
    /// <summary>
    /// Characters of the stored envelope. A vault of a few dozen mail accounts is a few kilobytes; the cap keeps a
    /// misbehaving or hostile client from turning the table into file storage.
    /// </summary>
    public const int MaxBlobLength = 64 * 1024;

    public async Task<SaveVaultResponse> ExecuteAsync(CancellationToken ct, SaveVaultRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Blob))
        {
            throw new BusinessException(ErrorCodes.VaultBlobRequired);
        }

        if (request.Blob.Length > MaxBlobLength)
        {
            throw new BusinessException(ErrorCodes.VaultBlobTooLarge);
        }

        if (request.ExpectedRevision < 0)
        {
            throw new BusinessException(ErrorCodes.BadRequest);
        }

        var vault = await db.Set<AgentVault>()
            .AsTracking()
            .SingleOrDefaultAsync(v => v.UserId == request.UserId, ct);
        if ((vault?.Revision ?? 0) != request.ExpectedRevision)
        {
            throw new ConflictException(ErrorCodes.VaultRevisionConflict);
        }

        if (vault is null)
        {
            vault = new AgentVault { UserId = request.UserId };
            db.Set<AgentVault>().Add(vault);
        }

        vault.Blob = request.Blob;
        vault.Revision = request.ExpectedRevision + 1;
        vault.UpdatedAt = time.GetUtcNow();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another machine wrote between the read and this save: the update matched no row with the read revision.
            throw new ConflictException(ErrorCodes.VaultRevisionConflict);
        }
        catch (Exception ex) when (ex is not DbUpdateConcurrencyException && vault.Revision == 1 && db.IsUniqueViolation(ex))
        {
            // Two first writers: this insert lost the primary key race. Any other database error is a server error.
            throw new ConflictException(ErrorCodes.VaultRevisionConflict);
        }

        return new SaveVaultResponse(vault.Revision);
    }
}
