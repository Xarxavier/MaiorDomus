using System.Security.Cryptography;
using System.Text;

namespace Maiordomus.Application.Common.Workspace;

/// <summary>A project as chat shows it: its key, a short title and the open tabs that belong to it.</summary>
public sealed record WorkspaceProject(string Key, string Title, IReadOnlyList<BridgeTab> Tabs);

/// <summary>Where text for a project goes: one tab, a choice between PCs, or nowhere.</summary>
public abstract record ProjectTarget
{
    private ProjectTarget()
    {
    }

    public sealed record Found(MachinePresence Machine, BridgeTab Tab) : ProjectTarget;

    /// <summary>The project is open on several PCs and none was chosen yet.</summary>
    public sealed record Ambiguous(IReadOnlyList<MachinePresence> Machines) : ProjectTarget;

    /// <summary>No online PC has a tab of the project.</summary>
    public sealed record None : ProjectTarget;
}

/// <summary>
/// Groups terminal tabs into projects. A tab whose agent reported a git remote (<see cref="BridgeTab.Project"/>)
/// belongs to that project on every machine, so the same repository open on two PCs is one project; any other
/// tab is a project of its own machine and folder (or of the tab itself when the folder is unknown). Keys are
/// opaque: folders are hashed, never shown.
/// </summary>
public static class WorkspaceProjects
{
    /// <summary>The key of the assistant's own topic; no project key can take it (they contain a <c>/</c> or a <c>:</c>).</summary>
    public const string AssistantKey = "assistant";

    /// <summary>
    /// Prefix of keys that belong to no project: a duplicate topic retired by migration 0.0.11 keeps its row (so
    /// <c>/topics_reset</c> can still delete it in Telegram) under <c>retired:&lt;chat&gt;:&lt;thread&gt;</c>.
    /// </summary>
    public const string RetiredPrefix = "retired:";

    public const int MaxTitleLength = 64;

    public static string KeyOf(string machine, BridgeTab tab) =>
        tab.Project is { } project ? NormalizeKey(project) : tab.Cwd is { } cwd ? $"local:{Hash(machine, cwd)}" : $"tab:{Hash(machine, tab.TabId)}";

    /// <summary>Whether a stored key is a retired duplicate (<see cref="RetiredPrefix"/>).</summary>
    public static bool IsRetired(string key) => key.StartsWith(RetiredPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The form every project key is compared and stored in: trimmed, lowercase, and the older Azure DevOps remote
    /// forms an agent released before that rewrite still reports (<c>ssh.dev.azure.com/v3/org/project/repo</c>,
    /// <c>org.visualstudio.com/[defaultcollection/]project/_git/repo</c>) rewritten to
    /// <c>dev.azure.com/org/project/_git/repo</c>, as the current agent does. Idempotent. Migration 0.0.11 applies the
    /// same rules to stored keys, and the unique index on <c>(user_id, lower(btrim(key)))</c> keeps one topic per key.
    /// </summary>
    public static string NormalizeKey(string key)
    {
        var normalized = key.Trim().ToLowerInvariant();
        var slash = normalized.IndexOf('/');
        if (slash <= 0)
        {
            return normalized;
        }

        var host = normalized[..slash];
        var segments = normalized[(slash + 1)..].Split('/');
        if (segments.Any(s => s.Length == 0))
        {
            return normalized;
        }

        if (host is "ssh.dev.azure.com" or "vs-ssh.visualstudio.com" && segments is ["v3", var sshOrg, var sshProject, var sshRepo])
        {
            return $"dev.azure.com/{sshOrg}/{sshProject}/_git/{sshRepo}";
        }

        const string VisualStudio = ".visualstudio.com";
        if (host.Length > VisualStudio.Length && host.EndsWith(VisualStudio, StringComparison.Ordinal) && host != "vs-ssh.visualstudio.com")
        {
            var rest = segments is ["defaultcollection", .. var tail] ? tail : segments;
            if (rest is [var project, "_git", var repo])
            {
                return $"dev.azure.com/{host[..^VisualStudio.Length]}/{project}/_git/{repo}";
            }
        }

        return normalized;
    }

    /// <summary>The repository name for a git project, else the tab's title.</summary>
    public static string TitleOf(BridgeTab tab)
    {
        var title = tab.Project is { } project
            ? project[(project.LastIndexOf('/') + 1)..]
            : string.IsNullOrWhiteSpace(tab.Title) ? tab.TabId : tab.Title;
        return BridgeRules.Clean(title, MaxTitleLength);
    }

    /// <summary>The projects open on one machine, in the order of their first tab.</summary>
    public static IReadOnlyList<WorkspaceProject> On(MachinePresence machine) =>
        [.. machine.Tabs
            .GroupBy(t => KeyOf(machine.Name, t))
            .Select(g => new WorkspaceProject(g.Key, TitleOf(g.First()), [.. g]))];

    /// <summary>The project of this key among the user's machines, or null when no tab of it is open.</summary>
    public static WorkspaceProject? Find(IReadOnlyList<MachinePresence> machines, string key) =>
        machines.SelectMany(On).FirstOrDefault(p => p.Key == NormalizeKey(key));

    /// <summary>
    /// The tab that text typed in a project's topic goes to. The PC the user chose (<paramref name="machine"/>) wins
    /// while it has a tab of the project; otherwise the only PC that has one; with several, the user chooses.
    /// On the PC, the tab used last, else the focused one, else one with Claude, else the first.
    /// </summary>
    public static ProjectTarget Resolve(IReadOnlyList<MachinePresence> machines, string key, string? machine, string? tabId)
    {
        key = NormalizeKey(key);
        var candidates = machines
            .Where(m => m is { Online: true, BridgeAvailable: true })
            .Select(m => (Machine: m, Tabs: m.Tabs.Where(t => KeyOf(m.Name, t) == key).ToList()))
            .Where(c => c.Tabs.Count > 0)
            .ToList();
        if (candidates.Count == 0)
        {
            return new ProjectTarget.None();
        }

        var chosen = candidates.FirstOrDefault(c => c.Machine.Name == machine);
        if (chosen.Machine is null)
        {
            if (candidates.Count > 1)
            {
                return new ProjectTarget.Ambiguous([.. candidates.Select(c => c.Machine)]);
            }

            chosen = candidates[0];
        }

        var tab = chosen.Tabs.FirstOrDefault(t => t.TabId == tabId && chosen.Machine.Name == machine)
            ?? chosen.Tabs.FirstOrDefault(t => t.Focused)
            ?? chosen.Tabs.FirstOrDefault(t => t.State != BridgeTabState.None)
            ?? chosen.Tabs[0];
        return new ProjectTarget.Found(chosen.Machine, tab);
    }

    /// <summary>The online PCs with a tab of the project, for the switch buttons.</summary>
    public static IReadOnlyList<MachinePresence> MachinesWith(IReadOnlyList<MachinePresence> machines, string key)
    {
        key = NormalizeKey(key);
        return [.. machines.Where(m => m is { Online: true, BridgeAvailable: true } && m.Tabs.Any(t => KeyOf(m.Name, t) == key))];
    }

    private static string Hash(string machine, string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{machine}\n{value}")))[..16];
}
