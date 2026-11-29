namespace Maiordomus.Host.Endpoints.Auth;

public static class AuthEndpoints
{
    public static RouteGroupBuilder MapAuth(this RouteGroupBuilder api)
    {
        api.MapRequestCode();
        api.MapVerify();
        api.MapLogout();
        api.MapMe();
        return api;
    }
}
