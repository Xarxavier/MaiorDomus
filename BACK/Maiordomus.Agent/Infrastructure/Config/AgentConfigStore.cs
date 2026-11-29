using System.Text.Json;
using Maiordomus.Agent.Infrastructure.Bridge;
using Maiordomus.Agent.Infrastructure.Connection;

namespace Maiordomus.Agent.Infrastructure.Config;

/// <summary>Reads and writes <c>maiordomus-agent.json</c> in the per-user config directory.</summary>
internal sealed class AgentConfigStore(string directory)
{
    public const string DirectoryVariable = "MAIORDOMUS_AGENT_CONFIG_DIR";
    public const string FileName = "maiordomus-agent.json";
    public const string HooksFileName = "hooks.json";

    public static readonly IReadOnlyList<string> Keys = ["serverUrl", "token", "claudePath", "workingDirectory", "model", "agentName", "projectsRoot", "cloneLayout"];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string Directory { get; } = directory;

    public string ConfigPath => Path.Combine(Directory, FileName);

    public string HooksPath => Path.Combine(Directory, HooksFileName);

    public static AgentConfigStore ForCurrentUser() => new(ResolveDirectory(Environment.GetEnvironmentVariable));

    public static string ResolveDirectory(Func<string, string?> getEnvironmentVariable)
    {
        var overridden = getEnvironmentVariable(DirectoryVariable);
        return !string.IsNullOrWhiteSpace(overridden)
            ? overridden
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "maiordomus");
    }

    public AgentConfig Load()
    {
        if (!File.Exists(ConfigPath))
        {
            return AgentConfig.Empty;
        }

        try
        {
            var file = JsonSerializer.Deserialize<ConfigFile>(File.ReadAllText(ConfigPath), JsonOptions) ?? new ConfigFile();
            return new AgentConfig(
                Blank(file.ServerUrl),
                Blank(file.Token),
                Blank(file.ClaudePath) ?? AgentConfig.DefaultClaudePath,
                Blank(file.WorkingDirectory),
                Blank(file.Model),
                Blank(file.AgentName),
                Blank(file.ProjectsRoot),
                Blank(file.CloneLayout));
        }
        catch (JsonException ex)
        {
            throw new AgentConfigException($"{ConfigPath} is not valid JSON: {ex.Message}");
        }
    }

    public void Set(string key, string value)
    {
        var config = Load();
        var trimmed = Blank(value);
        config = key switch
        {
            "serverUrl" when trimmed is not null && AgentEndpoints.ServerUrlProblem(trimmed) is { } problem =>
                throw new AgentConfigException(problem),
            "serverUrl" => config with { ServerUrl = trimmed?.TrimEnd('/') },
            "token" => config with { Token = trimmed },
            "claudePath" => config with { ClaudePath = trimmed ?? AgentConfig.DefaultClaudePath },
            "workingDirectory" => config with { WorkingDirectory = trimmed },
            "model" => config with { Model = trimmed },
            "agentName" when trimmed is not null && !BridgeRules.IsValidMachineName(trimmed) =>
                throw new AgentConfigException("agentName must be 1-64 characters of A-Z a-z 0-9 . _ - (it names this machine in chat)."),
            "agentName" => config with { AgentName = trimmed },
            "projectsRoot" when trimmed is not null && !LocalPaths.IsLocalAbsolute(trimmed) =>
                throw new AgentConfigException("projectsRoot must be an absolute local folder path, not a network share (repositories are cloned under it)."),
            "projectsRoot" => config with { ProjectsRoot = trimmed is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed)) },
            "cloneLayout" when trimmed is not null && (!trimmed.StartsWith("{root}", StringComparison.Ordinal) || !Workspace.CloneLayout.IsValidLayout(trimmed)) =>
                throw new AgentConfigException("cloneLayout must start with {root}, contain {repo} and use only {root} {host} {owner} {repo} {path}, e.g. {root}/{host}/{owner}/{repo}."),
            "cloneLayout" => config with { CloneLayout = trimmed },
            _ => throw new AgentConfigException($"Unknown key '{key}'. Valid keys: {string.Join(", ", Keys)}."),
        };

        Save(config);
    }

    public void Save(AgentConfig config)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var file = new ConfigFile
        {
            ServerUrl = config.ServerUrl,
            Token = config.Token,
            ClaudePath = config.ClaudePath,
            WorkingDirectory = config.WorkingDirectory,
            Model = config.Model,
            AgentName = config.AgentName,
            ProjectsRoot = config.ProjectsRoot,
            CloneLayout = config.CloneLayout,
        };

        // Write then move so a crash never leaves a half-written file holding the token.
        var temp = ConfigPath + ".tmp";
        PrivateFile.Write(temp, JsonSerializer.Serialize(file, JsonOptions));
        File.Move(temp, ConfigPath, overwrite: true);
    }

    public static IEnumerable<string> Show(AgentConfig config)
    {
        yield return $"serverUrl: {config.ServerUrl ?? "(not set)"}";
        yield return $"token: {MaskToken(config.Token)}";
        yield return $"claudePath: {config.ClaudePath}";
        yield return $"workingDirectory: {config.WorkingDirectory ?? "(not set)"}";
        yield return $"model: {config.Model ?? "(not set)"}";
        yield return $"agentName: {config.AgentName ?? $"(not set, using {MachineName(config)})"}";
        yield return $"projectsRoot: {config.ProjectsRoot ?? $"(not set, using {ProjectsRoot(config)})"}";
        yield return $"cloneLayout: {config.CloneLayout ?? $"(not set, using {Workspace.CloneLayout.GitHubLayout} for github.com, {Workspace.CloneLayout.OtherHostsLayout} otherwise)"}";
    }

    /// <summary>Where repositories cloned from chat go: <c>projectsRoot</c>, else <c>dev</c> in the user's profile folder.</summary>
    public static string ProjectsRoot(AgentConfig config) =>
        config.ProjectsRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "dev");

    /// <summary>Keeps the public <c>mdt_</c> prefix and last four characters so users can tell tokens apart.</summary>
    public static string MaskToken(string? token) => token switch
    {
        null => "(not set)",
        { Length: <= 8 } => "****",
        _ => $"{token[..4]}****{token[^4..]}",
    };

    /// <summary>
    /// The name this agent reports to the server, which tells the user's machines apart: <c>agentName</c>,
    /// else the computer name reduced to the characters the server accepts.
    /// </summary>
    public static string MachineName(AgentConfig config) => config.AgentName ?? BridgeRules.ToMachineName(Environment.MachineName);

    public static IReadOnlyList<string> MissingRequired(AgentConfig config)
    {
        var missing = new List<string>();
        if (Blank(config.ServerUrl) is null)
        {
            missing.Add("serverUrl");
        }

        if (Blank(config.Token) is null)
        {
            missing.Add("token");
        }

        if (Blank(config.WorkingDirectory) is null)
        {
            missing.Add("workingDirectory");
        }

        return missing;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class ConfigFile
    {
        public string? ServerUrl { get; set; }

        public string? Token { get; set; }

        public string? ClaudePath { get; set; }

        public string? WorkingDirectory { get; set; }

        public string? Model { get; set; }

        public string? AgentName { get; set; }

        public string? ProjectsRoot { get; set; }

        public string? CloneLayout { get; set; }
    }
}
