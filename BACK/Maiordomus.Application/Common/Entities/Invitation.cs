namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// Lets a new address sign up. Unlike sign-in codes and tokens, the code is kept readable: the admin
/// lists and shares it later, and on its own it only allows creating an account, never entering one.
/// When <see cref="Email"/> is set, only that address may use it.
/// </summary>
public class Invitation
{
    public Guid Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? Note { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public Guid? UsedByUserId { get; set; }

    /// <summary>Optimistic concurrency token (Postgres <c>xmin</c>): one invitation can create one user only, even under parallel sign-ups.</summary>
    public uint Version { get; set; }
}
