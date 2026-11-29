namespace Maiordomus.Application.Features.Memory.GetObservation;

/// <param name="History">Earlier versions, newest first; empty unless requested.</param>
public sealed record GetObservationResponse(
    Guid Id,
    string Type,
    string Title,
    string Content,
    string? TopicKey,
    bool Pinned,
    int RevisionCount,
    int DuplicateCount,
    DateTimeOffset? ReviewAfter,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<ObservationVersionItem> History);

public sealed record ObservationVersionItem(int Version, string Title, string Content, DateTimeOffset CreatedAt);
