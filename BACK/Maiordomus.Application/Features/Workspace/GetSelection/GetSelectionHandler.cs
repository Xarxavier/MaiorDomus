using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Workspace.GetSelection;

public sealed class GetSelectionHandler(IMaiordomusDb db) : IGetSelectionHandler
{
    public async Task<GetSelectionResponse> ExecuteAsync(CancellationToken ct, GetSelectionRequest request) =>
        await db.Set<WorkspaceSelection>()
            .Where(s => s.UserId == request.UserId)
            .Select(s => new GetSelectionResponse(s.Mode, s.Machine, s.TabId, s.WorkEnabled, s.Asleep, s.EchoPrompts))
            .SingleOrDefaultAsync(ct)
        ?? GetSelectionResponse.Default;
}
