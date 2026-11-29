namespace Maiordomus.Application.Features.Invitations.ListInvitations;

public interface IListInvitationsHandler
{
    /// <summary>Every invitation, newest first, with its code so the admin can share it again.</summary>
    Task<ListInvitationsResponse> ExecuteAsync(CancellationToken ct, ListInvitationsRequest request);
}
