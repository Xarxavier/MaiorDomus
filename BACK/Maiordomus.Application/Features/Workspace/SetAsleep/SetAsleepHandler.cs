using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Workspace.SetAsleep;

public sealed class SetAsleepHandler(IMaiordomusDb db, TimeProvider time) : ISetAsleepHandler
{
    public async Task<SetAsleepResponse> ExecuteAsync(CancellationToken ct, SetAsleepRequest request)
    {
        var selection = await db.Set<WorkspaceSelection>()
            .AsTracking()
            .SingleOrDefaultAsync(s => s.UserId == request.UserId, ct);
        if (selection is null)
        {
            selection = new WorkspaceSelection { UserId = request.UserId, Mode = WorkspaceMode.Assistant };
            db.Set<WorkspaceSelection>().Add(selection);
        }

        var changed = selection.Asleep != request.Asleep;
        selection.Asleep = request.Asleep;
        if (request.Asleep)
        {
            selection.Mode = WorkspaceMode.Assistant;
        }

        selection.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return new SetAsleepResponse(changed);
    }
}
