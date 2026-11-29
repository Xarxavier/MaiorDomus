namespace Maiordomus.Application.Features.Invitations.CreateInvitation;

/// <param name="AdminUserId">The authenticated admin, taken from the principal.</param>
/// <param name="Email">When set, only this address can use the invitation.</param>
/// <param name="Note">Free text for the admin (who it is for).</param>
public sealed record CreateInvitationRequest(Guid AdminUserId, string? Email, string? Note);
