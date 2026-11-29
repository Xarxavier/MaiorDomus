namespace Maiordomus.Application.Features.Memory;

/// <summary>The closed list of observation types of the memory contract, and how long each stays fresh.</summary>
public static class ObservationTypes
{
    public const string Decision = "decision";
    public const string Preference = "preference";
    public const string Fact = "fact";
    public const string Person = "person";
    public const string Finance = "finance";
    public const string Task = "task";
    public const string Learning = "learning";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [Decision, Preference, Fact, Person, Finance, Task, Learning, Other];

    /// <summary>The canonical (lowercase) type, or null when it is not in the contract list.</summary>
    public static string? Normalize(string? type)
    {
        var candidate = type?.Trim().ToLowerInvariant();
        return candidate is not null && All.Contains(candidate) ? candidate : null;
    }

    /// <summary>
    /// When a memory of this type is worth re-checking: tastes and money change fast, facts about the
    /// world and people slowly, everything else in between.
    /// </summary>
    public static DateTimeOffset ReviewAfter(string type, DateTimeOffset from) => type switch
    {
        Preference or Finance => from.AddMonths(3),
        Fact or Person => from.AddMonths(12),
        _ => from.AddMonths(6)
    };
}
