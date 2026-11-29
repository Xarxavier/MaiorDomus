using System.Security.Claims;
using Maiordomus.Application.Features.Invitations.CreateInvitation;
using Maiordomus.Host.Security;

namespace Maiordomus.Host.Endpoints.Admin;

public static class CreateInvitationEndpoint
{
    public sealed record Body(string? Email, string? Note);

    public static RouteGroupBuilder MapCreateInvitation(this RouteGroupBuilder admin)
    {
        admin.MapPost("/invitations", async (Body body, ClaimsPrincipal user, ICreateInvitationHandler handler, CancellationToken ct) =>
            TypedResults.Ok(await handler.ExecuteAsync(ct, new CreateInvitationRequest(user.GetUserId(), body.Email, body.Note))));
        return admin;
    }
}
