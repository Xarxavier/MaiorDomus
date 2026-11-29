using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Memory.DeleteObservation;

public sealed class DeleteObservationHandler(IMaiordomusDb db, TimeProvider time) : IDeleteObservationHandler
{
    public async Task<DeleteObservationResponse> ExecuteAsync(CancellationToken ct, DeleteObservationRequest request)
    {
        var row = await db.Set<Observation>()
            .AsTracking()
            .SingleOrDefaultAsync(o => o.Id == request.Id && o.UserId == request.UserId && o.DeletedAt == null, ct)
            ?? throw new NotFoundException(ErrorCodes.MemoryNotFound);

        row.DeletedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return new DeleteObservationResponse();
    }
}
