using System.Security.Claims;
using Maiordomus.Application.Features.Workspace.GetAgentState;
using Maiordomus.Host.Security;
using Microsoft.AspNetCore.Authorization;

namespace Maiordomus.Host.Endpoints.Agent;

/// <summary>
/// <c>GET /api/agent/state</c>: what the token owner's agents should be doing, <c>{ "awake": bool, "workEnabled": bool }</c>.
/// A sleeping agent polls it (every 30 seconds) instead of keeping a WebSocket open, and reconnects once awake.
/// </summary>
public static class AgentStateEndpoint
{
    /// <summary>Personal access token only, like the agent socket: it is the agent asking, not a browser.</summary>
    private static readonly AuthorizeAttribute TokenOnly = new() { AuthenticationSchemes = AuthSchemes.Token };

    public static RouteGroupBuilder MapAgentState(this RouteGroupBuilder api)
    {
        api.MapGet("/agent/state", async (ClaimsPrincipal user, IGetAgentStateHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.ExecuteAsync(ct, new GetAgentStateRequest(user.GetUserId()))))
            .RequireAuthorization(TokenOnly);
        return api;
    }
}
