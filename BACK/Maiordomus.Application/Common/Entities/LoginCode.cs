namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// A one-time sign-in code. Only its hash is stored, so a database leak does not hand out live codes.
/// <see cref="InvitationId"/> remembers the invitation that entitled a new address to the code, so the
/// verify step can create the user from exactly that invitation.
/// </summary>
public class LoginCode
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public string CodeHash { get; set; } = string.Empty;
    public Guid? InvitationId { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public string? RequestedFromIp { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// Optimistic concurrency token (Postgres <c>xmin</c>): of two parallel verifies of the same correct
    /// code, only one save succeeds, so a code is consumed once. Attempts are counted separately by an
    /// atomic conditional update (<c>ILoginCodeAttempts</c>), because read-increment-save loses parallel guesses.
    /// </summary>
    public uint Version { get; set; }
}
