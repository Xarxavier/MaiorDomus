using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Memory.SaveObservation;

public sealed class SaveObservationHandler(IMaiordomusDb db, TimeProvider time) : ISaveObservationHandler
{
    public const int MaxTitleLength = 200;
    public const int MaxTopicKeyLength = 200;

    /// <summary>A repeat within this window is the model re-saving the same thing, not a new memory.</summary>
    public static readonly TimeSpan DedupeWindow = TimeSpan.FromMinutes(15);

    public async Task<SaveObservationResponse> ExecuteAsync(CancellationToken ct, SaveObservationRequest request)
    {
        // Redaction comes first so nothing below (validation, hash, version snapshot) ever sees a secret.
        var title = MemoryText.StripPrivate(request.Title ?? string.Empty).Trim();
        var content = MemoryText.StripPrivate(request.Content ?? string.Empty).Trim();
        var type = ObservationTypes.Normalize(request.Type) ?? throw new BusinessException(ErrorCodes.MemoryInvalidType);
        var topicKey = NormalizeTopicKey(request.TopicKey);

        if (title.Length == 0)
        {
            throw new BusinessException(ErrorCodes.MemoryTitleRequired);
        }

        if (title.Length > MaxTitleLength)
        {
            throw new BusinessException(ErrorCodes.MemoryTitleTooLong);
        }

        if (content.Length == 0)
        {
            throw new BusinessException(ErrorCodes.MemoryContentRequired);
        }

        if (topicKey?.Length > MaxTopicKeyLength)
        {
            throw new BusinessException(ErrorCodes.MemoryTopicKeyTooLong);
        }

        // Cut rather than reject: the model rarely retries a refused save, so most of a memory beats none.
        var truncated = content.Length > MemoryText.MaxContentLength;
        if (truncated)
        {
            content = content[..MemoryText.MaxContentLength];
        }

        var now = time.GetUtcNow();
        var hash = MemoryText.NormalizedHash(content);
        var observations = db.Set<Observation>().AsTracking();

        if (topicKey is not null)
        {
            var topic = await observations.SingleOrDefaultAsync(
                o => o.UserId == request.UserId && o.TopicKey == topicKey && o.DeletedAt == null, ct);
            if (topic is not null)
            {
                db.Set<ObservationVersion>().Add(new ObservationVersion
                {
                    ObservationId = topic.Id,
                    Version = topic.RevisionCount,
                    Title = topic.Title,
                    Content = topic.Content,
                    CreatedAt = now
                });
                topic.Type = type;
                topic.Title = title;
                topic.Content = content;
                topic.NormalizedHash = hash;
                topic.RevisionCount++;
                topic.ReviewAfter = ObservationTypes.ReviewAfter(type, now);
                topic.UpdatedAt = now;
                topic.LastSeenAt = now;
                await db.SaveChangesAsync(ct);
                return Response(topic, SaveObservationAction.Updated, truncated);
            }
        }

        var since = now - DedupeWindow;
        var duplicate = await observations
            .Where(o => o.UserId == request.UserId && o.DeletedAt == null && o.NormalizedHash == hash
                && o.Type == type && o.Title == title && o.CreatedAt >= since)
            .OrderByDescending(o => o.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (duplicate is not null)
        {
            duplicate.DuplicateCount++;
            duplicate.LastSeenAt = now;
            await db.SaveChangesAsync(ct);
            return Response(duplicate, SaveObservationAction.Deduplicated, truncated);
        }

        var row = new Observation
        {
            Id = Guid.CreateVersion7(now),
            UserId = request.UserId,
            Type = type,
            Title = title,
            Content = content,
            TopicKey = topicKey,
            NormalizedHash = hash,
            ReviewAfter = ObservationTypes.ReviewAfter(type, now),
            LastSeenAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Set<Observation>().Add(row);
        await db.SaveChangesAsync(ct);
        return Response(row, SaveObservationAction.Created, truncated);
    }

    /// <summary>Trimmed and lowercased so "Finance/Budget" and "finance/budget " name the same topic; blank means none.</summary>
    private static string? NormalizeTopicKey(string? topicKey)
    {
        var key = topicKey?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(key) ? null : key;
    }

    private static SaveObservationResponse Response(Observation row, SaveObservationAction action, bool truncated) =>
        new(row.Id, action, row.RevisionCount, row.DuplicateCount, truncated);
}
