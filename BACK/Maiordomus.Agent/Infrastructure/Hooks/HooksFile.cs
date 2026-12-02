using System.Text.Json;
using System.Text.RegularExpressions;
using Maiordomus.Agent.Infrastructure.Mail;

namespace Maiordomus.Agent.Infrastructure.Hooks;

/// <summary>
/// Loads and validates <c>hooks.json</c>. Hooks are defined only on the user's machine — never by
/// the server — so a compromised server cannot make the agent run arbitrary commands.
/// </summary>
internal static partial class HooksFile
{
    private const int DefaultTimeoutSeconds = 30;
    private const int MaxTimeoutSeconds = 3600;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>A missing file means the user exposes no hooks, which is a valid setup.</summary>
    public static IReadOnlyList<HookDefinition> Load(string path, CommandResolver? resolver = null) =>
        LoadWithWarnings(path, resolver).Hooks;

    public static HooksLoadResult LoadWithWarnings(string path, CommandResolver? resolver = null) =>
        File.Exists(path) ? ParseWithWarnings(File.ReadAllText(path), resolver) : new HooksLoadResult([], []);

    public static IReadOnlyList<HookDefinition> Parse(string json, CommandResolver? resolver = null) =>
        ParseWithWarnings(json, resolver).Hooks;

    /// <summary>
    /// The valid hooks plus warnings for hooks that were skipped without invalidating the file (today: names that collide
    /// with the built-in mail tools). Any other problem still makes the whole file invalid.
    /// <paramref name="resolver"/> decides which commands are Windows batch scripts; it defaults to
    /// this process's environment.
    /// </summary>
    public static HooksLoadResult ParseWithWarnings(string json, CommandResolver? resolver = null)
    {
        resolver ??= CommandResolver.Current();
        HooksDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<HooksDocument>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new HooksFileException($"hooks.json is not valid: {ex.Message}");
        }

        if (document?.Hooks is null)
        {
            throw new HooksFileException("hooks.json must be an object with a \"hooks\" array.");
        }

        var hooks = new List<HookDefinition>();
        var warnings = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in document.Hooks)
        {
            // Built-in tools share the server: the mail tools own this prefix. Skipping only this hook keeps the user's other
            // hooks working, and a hook can never shadow or impersonate a mail tool.
            if (entry?.Name is { } reserved && MailToolCatalog.IsMailTool(reserved))
            {
                warnings.Add($"Hook '{reserved}' was skipped: names starting with '{MailToolCatalog.ReservedPrefix}' are reserved for the built-in mail tools. Rename it in hooks.json.");
                continue;
            }

            var hook = Validate(entry, resolver);
            if (!names.Add(hook.Name))
            {
                throw new HooksFileException($"Duplicate hook name '{hook.Name}'.");
            }

            hooks.Add(hook);
        }

        return new HooksLoadResult(hooks, warnings);
    }

    /// <summary>Placeholder names referenced by an argument template.</summary>
    public static IEnumerable<string> Placeholders(string argument) =>
        PlaceholderRegex().Matches(argument).Select(m => m.Groups[1].Value);

    public static Regex Placeholder => PlaceholderRegex();

    private static HookDefinition Validate(HookEntry? entry, CommandResolver resolver)
    {
        if (entry is null)
        {
            throw new HooksFileException("hooks.json contains an empty hook entry.");
        }

        // MCP tool names become part of "mcp__hooks__<name>", so keep them to a safe identifier set.
        if (entry.Name is null || !NameRegex().IsMatch(entry.Name))
        {
            throw new HooksFileException($"Hook name '{entry.Name}' is invalid: use 1-64 letters, digits, '_' or '-'.");
        }

        if (string.IsNullOrWhiteSpace(entry.Description))
        {
            throw new HooksFileException($"Hook '{entry.Name}' needs a description so Claude knows when to use it.");
        }

        if (string.IsNullOrWhiteSpace(entry.Command))
        {
            throw new HooksFileException($"Hook '{entry.Name}' needs a command.");
        }

        // cmd.exe would re-parse the arguments of a batch script, so placeholders could inject commands.
        // A command that is not found is fine here: it fails when called, as before.
        if (resolver.IsShellScript(entry.Command, out var resolved))
        {
            throw new HooksFileException(
                $"Hook '{entry.Name}' command '{entry.Command}' resolves to '{resolved ?? entry.Command}', a .cmd/.bat script. "
                + "Windows runs those through cmd.exe, which would interpret hook arguments as shell syntax; use a native executable.");
        }

        var parameters = entry.Parameters ?? [];
        foreach (var parameter in parameters.Keys)
        {
            if (!ParameterRegex().IsMatch(parameter))
            {
                throw new HooksFileException($"Hook '{entry.Name}' has an invalid parameter name '{parameter}'.");
            }
        }

        var args = entry.Args ?? [];
        foreach (var placeholder in args.SelectMany(Placeholders))
        {
            if (!parameters.ContainsKey(placeholder))
            {
                throw new HooksFileException($"Hook '{entry.Name}' uses {{{placeholder}}} but declares no parameter '{placeholder}' (missing parameter).");
            }
        }

        var timeout = entry.TimeoutSeconds ?? DefaultTimeoutSeconds;
        if (timeout is < 1 or > MaxTimeoutSeconds)
        {
            throw new HooksFileException($"Hook '{entry.Name}' timeoutSeconds must be between 1 and {MaxTimeoutSeconds}.");
        }

        return new HookDefinition(entry.Name, entry.Description, entry.Command, args, parameters, TimeSpan.FromSeconds(timeout));
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex NameRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex ParameterRegex();

    [GeneratedRegex(@"\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex PlaceholderRegex();

    private sealed class HooksDocument
    {
        public List<HookEntry?>? Hooks { get; set; }
    }

    private sealed class HookEntry
    {
        public string? Name { get; set; }

        public string? Description { get; set; }

        public string? Command { get; set; }

        public List<string>? Args { get; set; }

        public Dictionary<string, string>? Parameters { get; set; }

        public int? TimeoutSeconds { get; set; }
    }
}

internal sealed record HooksLoadResult(IReadOnlyList<HookDefinition> Hooks, IReadOnlyList<string> Warnings);
