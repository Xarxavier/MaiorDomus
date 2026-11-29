using Maiordomus.Host.Security;

namespace Maiordomus.Host.Endpoints.Admin;

public static class AdminEndpoints
{
    public static RouteGroupBuilder MapAdmin(this RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/admin").RequireAuthorization(AuthPolicies.Admin);
        admin.MapCreateInvitation();
        admin.MapListInvitations();
        return api;
    }
}
