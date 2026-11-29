using Maiordomus.Application.Features.Invitations.ListInvitations;

namespace Maiordomus.Host.Endpoints.Admin;

public static class ListInvitationsEndpoint
{
    public static RouteGroupBuilder MapListInvitations(this RouteGroupBuilder admin)
    {
        admin.MapGet("/invitations", async (IListInvitationsHandler handler, CancellationToken ct) =>
            TypedResults.Ok((await handler.ExecuteAsync(ct, new ListInvitationsRequest())).Items));
        return admin;
    }
}
