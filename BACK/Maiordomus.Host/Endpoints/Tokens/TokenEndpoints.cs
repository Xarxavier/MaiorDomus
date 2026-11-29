namespace Maiordomus.Host.Endpoints.Tokens;

public static class TokenEndpoints
{
    public static RouteGroupBuilder MapTokens(this RouteGroupBuilder api)
    {
        api.MapCreateToken();
        api.MapListTokens();
        api.MapRevokeToken();
        return api;
    }
}
