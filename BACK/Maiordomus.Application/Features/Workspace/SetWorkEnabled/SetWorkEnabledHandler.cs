using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Workspace.SetWorkEnabled;

public sealed class SetWorkEnabledHandler(IMaiordomusDb db, TimeProvider time) : ISetWorkEnabledHandler
{
    public async Task<SetWorkEnabledResponse> ExecuteAsync(CancellationToken ct, SetWorkEnabledRequest request)
    {
        var selection = await db.Set<WorkspaceSelection>()
            .AsTracking()
            .SingleOrDefaultAsync(s => s.UserId == request.UserId, ct);
        if (selection is null)
        {
            selection = new WorkspaceSelection { UserId = request.UserId, Mode = WorkspaceMode.Assistant };
            db.Set<WorkspaceSelection>().Add(selection);
        }

        // Checked on the row this same write changes: a sleeping assistant never gets its Work switch changed.
        if (selection.Asleep)
        {
            return new SetWorkEnabledResponse(Changed: false, Asleep: true);
        }

        var changed = selection.WorkEnabled != request.Enabled;
        selection.WorkEnabled = request.Enabled;
        if (!request.Enabled)
        {
            selection.Mode = WorkspaceMode.Assistant;
        }

        selection.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return new SetWorkEnabledResponse(changed);
    }
}
