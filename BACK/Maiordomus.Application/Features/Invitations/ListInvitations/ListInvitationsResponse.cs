namespace Maiordomus.Application.Features.Invitations.ListInvitations;

public sealed record ListInvitationsResponse(IReadOnlyList<InvitationItem> Items);

/// <summary>One invitation as the admin panel shows it; <see cref="UsedAt"/> is set once it created an account.</summary>
public sealed record InvitationItem(
    string Code,
    string? Email,
    string? Note,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? UsedAt);
