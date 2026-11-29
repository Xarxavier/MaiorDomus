namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// A bearer credential for the agent and the MCP endpoint. Only the SHA-256 hash of the token is stored;
/// the token itself is shown once at creation. Revoked tokens are kept (with <see cref="RevokedAt"/>) for audit.
/// </summary>
public class PersonalAccessToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}
