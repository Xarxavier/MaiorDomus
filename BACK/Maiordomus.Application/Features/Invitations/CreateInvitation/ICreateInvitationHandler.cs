namespace Maiordomus.Application.Features.Invitations.CreateInvitation;

public interface ICreateInvitationHandler
{
    /// <summary>Creates an invitation and returns its code for the admin to share.</summary>
    Task<CreateInvitationResponse> ExecuteAsync(CancellationToken ct, CreateInvitationRequest request);
}
