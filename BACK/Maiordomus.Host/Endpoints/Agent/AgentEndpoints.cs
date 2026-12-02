namespace Maiordomus.Host.Endpoints.Agent;

public static class AgentEndpoints
{
    public static RouteGroupBuilder MapAgent(this RouteGroupBuilder api)
    {
        api.MapAgentWebSocket();
        api.MapAgentState();
        api.MapAgentVault();
        return api;
    }
}
