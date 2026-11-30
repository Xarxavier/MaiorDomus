namespace Maiordomus.Application.Features.Workspace.GetAgentState;

public interface IGetAgentStateHandler
{
    /// <summary>What the user's agents should be doing: awake or asleep, and whether Work mode machinery may run.</summary>
    Task<GetAgentStateResponse> ExecuteAsync(CancellationToken ct, GetAgentStateRequest request);
}
