using Maiordomus.Application.Common.Entities;

namespace Maiordomus.Application.Features.Memory;

/// <summary>
/// Compact view of an observation for search results and session context: a preview instead of the
/// full content (progressive disclosure: call get for the whole text).
/// </summary>
public sealed record ObservationSummary(
    Guid Id,
    string Type,
    string Title,
    string? TopicKey,
    string Preview,
    bool Pinned,
    DateTimeOffset UpdatedAt)
{
    public static ObservationSummary From(Observation o) =>
        new(o.Id, o.Type, o.Title, o.TopicKey, MemoryText.Preview(o.Content), o.Pinned, o.UpdatedAt);
}
