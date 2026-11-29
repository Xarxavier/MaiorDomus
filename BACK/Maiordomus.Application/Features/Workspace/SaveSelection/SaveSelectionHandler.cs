using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Workspace.SaveSelection;

public sealed class SaveSelectionHandler(IMaiordomusDb db, TimeProvider time) : ISaveSelectionHandler
{
    public async Task<SaveSelectionResponse> ExecuteAsync(CancellationToken ct, SaveSelectionRequest request)
    {
        if ((request.Machine is not null && !BridgeRules.IsValidMachineName(request.Machine))
            || (request.TabId is not null && !BridgeRules.IsValidTabId(request.TabId))
            || !Enum.IsDefined(request.Mode))
        {
            throw new BusinessException(ErrorCodes.WorkspaceSelectionInvalid);
        }

        var selection = await db.Set<WorkspaceSelection>()
            .AsTracking()
            .SingleOrDefaultAsync(s => s.UserId == request.UserId, ct);
        if (selection is null)
        {
            selection = new WorkspaceSelection { UserId = request.UserId };
            db.Set<WorkspaceSelection>().Add(selection);
        }

        selection.Mode = request.Mode;
        selection.Machine = request.Machine;
        selection.TabId = request.TabId;
        selection.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return new SaveSelectionResponse();
    }
}
