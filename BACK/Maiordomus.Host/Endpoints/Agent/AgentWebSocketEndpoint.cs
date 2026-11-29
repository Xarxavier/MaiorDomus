using System.Net.WebSockets;
using System.Security.Claims;
using Maiordomus.Host.Agents;
using Maiordomus.Host.Security;
using Microsoft.AspNetCore.Authorization;

namespace Maiordomus.Host.Endpoints.Agent;

public static class AgentWebSocketEndpoint
{
    /// <summary>
    /// Personal access token only: the agent is a program on the user's machine, and a browser session
    /// must never be able to impersonate it (and receive the user's prompts).
    /// </summary>
    private static readonly AuthorizeAttribute TokenOnly = new() { AuthenticationSchemes = AuthSchemes.Token };

    public static RouteGroupBuilder MapAgentWebSocket(this RouteGroupBuilder api)
    {
        api.MapGet("/agent/ws", async Task<IResult> (HttpContext context, ClaimsPrincipal user, AgentHub hub, IHostApplicationLifetime lifetime) =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    return TypedResults.BadRequest();
                }

                var userId = user.GetUserId();
                var tokenId = user.GetTokenId()
                    ?? throw new InvalidOperationException("The agent socket requires a personal access token.");
                using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
                using var socket = new WebSocketAgentSocket(webSocket);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);

                // The name only tells this user's machines apart; an invalid one counts as "default".
                var machine = context.Request.Headers[AgentHub.MachineHeader].ToString();
                try
                {
                    // Inside the try: a connect cancelled after registering must still be disconnected,
                    // or a ghost live connection could carry a prompt until the in-flight timeout.
                    await hub.ConnectAsync(userId, tokenId, string.IsNullOrEmpty(machine) ? null : machine, socket, stop.Token);
                    await foreach (var frame in socket.ReceiveAsync(stop.Token))
                    {
                        await hub.HandleFrameAsync(userId, socket, frame, stop.Token);
                    }

                    if (webSocket.State == WebSocketState.CloseReceived)
                    {
                        await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Bye", stop.Token);
                    }
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
                {
                    // Abrupt disconnect or shutdown: the agent reconnects and pending prompts are re-sent.
                }
                finally
                {
                    await hub.DisconnectAsync(userId, socket);
                }

                return TypedResults.Empty;
            })
            .RequireAuthorization(TokenOnly);
        return api;
    }
}
