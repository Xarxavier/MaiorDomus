namespace Maiordomus.Application.Features.Invitations.CreateInvitation;

public sealed record CreateInvitationResponse(string Code, DateTimeOffset ExpiresAt);
