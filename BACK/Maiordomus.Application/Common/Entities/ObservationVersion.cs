namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// The text an observation had before a topic upsert replaced it. <see cref="Version"/> is the
/// revision number that text had, so history reads 1, 2, ... up to the live row's revision - 1.
/// </summary>
public class ObservationVersion
{
    public Guid ObservationId { get; set; }
    public int Version { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
