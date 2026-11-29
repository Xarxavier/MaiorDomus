using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Memory.PinObservation;

/// <summary>Pinning is metadata, so it leaves <c>updated_at</c> (and with it the recency order) untouched.</summary>
public sealed class PinObservationHandler(IMaiordomusDb db) : IPinObservationHandler
{
    public async Task<PinObservationResponse> ExecuteAsync(CancellationToken ct, PinObservationRequest request)
    {
        var row = await db.Set<Observation>()
            .AsTracking()
            .SingleOrDefaultAsync(o => o.Id == request.Id && o.UserId == request.UserId && o.DeletedAt == null, ct)
            ?? throw new NotFoundException(ErrorCodes.MemoryNotFound);

        row.Pinned = request.Pinned;
        await db.SaveChangesAsync(ct);
        return new PinObservationResponse(row.Id, row.Pinned);
    }
}
