using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Memory.GetObservation;

public sealed class GetObservationHandler(IMaiordomusDb db) : IGetObservationHandler
{
    public async Task<GetObservationResponse> ExecuteAsync(CancellationToken ct, GetObservationRequest request)
    {
        var o = await db.Set<Observation>()
            .SingleOrDefaultAsync(x => x.Id == request.Id && x.UserId == request.UserId && x.DeletedAt == null, ct)
            ?? throw new NotFoundException(ErrorCodes.MemoryNotFound);

        IReadOnlyList<ObservationVersionItem> history = [];
        if (request.IncludeHistory)
        {
            history = await db.Set<ObservationVersion>()
                .Where(v => v.ObservationId == o.Id)
                .OrderByDescending(v => v.Version)
                .Select(v => new ObservationVersionItem(v.Version, v.Title, v.Content, v.CreatedAt))
                .ToListAsync(ct);
        }

        return new GetObservationResponse(
            o.Id, o.Type, o.Title, o.Content, o.TopicKey, o.Pinned, o.RevisionCount, o.DuplicateCount,
            o.ReviewAfter, o.CreatedAt, o.UpdatedAt, history);
    }
}
