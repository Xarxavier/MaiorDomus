namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// Free-form content the user asked to keep (lists, ideas, instructions). Unlike memory observations,
/// notes are never deduplicated or rewritten on their own: they are the user's text.
/// </summary>
public class Note
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
