namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// One memory the user's Claude decided to keep (a decision, a preference, a fact...). Rows are
/// soft-deleted (<see cref="DeletedAt"/>) so an accidental delete can be recovered by hand, and a
/// <see cref="TopicKey"/> lets an evolving topic be updated in place instead of piling up copies.
/// </summary>
public class Observation
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }

    /// <summary>One of <c>ObservationTypes.All</c>.</summary>
    public string Type { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;

    /// <summary>Stable key of an evolving topic; saving with a live key updates that row.</summary>
    public string? TopicKey { get; set; }

    /// <summary>SHA-256 of the lowercased, whitespace-collapsed content; detects repeated saves.</summary>
    public string NormalizedHash { get; set; } = string.Empty;

    /// <summary>1 on insert; +1 on every topic upsert (each one snapshots the previous text).</summary>
    public int RevisionCount { get; set; } = 1;

    /// <summary>1 on insert; +1 each time the same content is saved again within the dedupe window.</summary>
    public int DuplicateCount { get; set; } = 1;

    public bool Pinned { get; set; }

    /// <summary>When the memory is old enough to be worth re-checking; depends on its type.</summary>
    public DateTimeOffset? ReviewAfter { get; set; }

    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}
