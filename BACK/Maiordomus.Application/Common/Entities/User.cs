namespace Maiordomus.Application.Common.Entities;

/// <summary>A person who can sign in. The email is stored lowercase so lookups never depend on casing.</summary>
public class User
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public bool IsAdmin { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
}
