using Maiordomus.Application.Features.Workspace.GetSelection;

namespace Maiordomus.Application.Features.Workspace.GetAgentState;

public sealed class GetAgentStateHandler(IGetSelectionHandler selection) : IGetAgentStateHandler
{
    public async Task<GetAgentStateResponse> ExecuteAsync(CancellationToken ct, GetAgentStateRequest request)
    {
        var current = await selection.ExecuteAsync(ct, new GetSelectionRequest(request.UserId));
        return new GetAgentStateResponse(!current.Asleep, current.WorkOn);
    }
}
