using Maiordomus.Application.Common.Entities;

namespace Maiordomus.Application.Features.Memory;

/// <summary>
/// The rank boosts of the memory contract: <c>text score × (1 + 0.1·pinned + 0.06·recency + 0.04·stability)</c>.
/// The Postgres adapter repeats these formulas in SQL; keep both in step.
/// </summary>
public static class ObservationRanking
{
    public const double PinnedWeight = 0.1;
    public const double RecencyWeight = 0.06;
    public const double StabilityWeight = 0.04;

    /// <summary>Age, in days, at which recency has fallen to one half.</summary>
    public const double RecencyHalfLifeDays = 30;

    /// <summary>Repeats (revisions + duplicates beyond the first) at which stability saturates.</summary>
    public const int StabilitySaturation = 10;

    // Text weights per field, Postgres' ts_rank defaults for tsvector weights A, B and C.
    public const double TitleWeight = 1.0;
    public const double TopicKeyWeight = 0.4;
    public const double ContentWeight = 0.2;

    /// <summary>Score of one short term found by the trigram/contains fallback.</summary>
    public const double ShortTermWeight = 0.1;

    /// <summary>1 when just touched, 1/2 after <see cref="RecencyHalfLifeDays"/>, towards 0 afterwards.</summary>
    public static double Recency(DateTimeOffset updatedAt, DateTimeOffset now) =>
        1.0 / (1.0 + Math.Max(0, (now - updatedAt).TotalDays) / RecencyHalfLifeDays);

    /// <summary>
    /// 0 for a memory saved once, up to 1 for one confirmed again and again: something the user kept
    /// coming back to is more likely to matter.
    /// </summary>
    public static double Stability(int revisionCount, int duplicateCount) =>
        Math.Min(Math.Max(0, revisionCount - 1 + duplicateCount - 1), StabilitySaturation) / (double)StabilitySaturation;

    public static double Boost(Observation observation, DateTimeOffset now) =>
        1.0
        + (observation.Pinned ? PinnedWeight : 0)
        + RecencyWeight * Recency(observation.UpdatedAt, now)
        + StabilityWeight * Stability(observation.RevisionCount, observation.DuplicateCount);
}
