using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Workspace.SetEchoPrompts;

public sealed class SetEchoPromptsHandler(IMaiordomusDb db, TimeProvider time) : ISetEchoPromptsHandler
{
    public async Task<SetEchoPromptsResponse> ExecuteAsync(CancellationToken ct, SetEchoPromptsRequest request)
    {
        var selection = await db.Set<WorkspaceSelection>()
            .AsTracking()
            .SingleOrDefaultAsync(s => s.UserId == request.UserId, ct);
        if (selection is null)
        {
            selection = new WorkspaceSelection { UserId = request.UserId, Mode = WorkspaceMode.Assistant };
            db.Set<WorkspaceSelection>().Add(selection);
        }

        var changed = selection.EchoPrompts != request.Enabled;
        selection.EchoPrompts = request.Enabled;
        selection.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return new SetEchoPromptsResponse(changed);
    }
}
