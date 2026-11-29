namespace Maiordomus.Agent.Infrastructure.Config;

/// <summary>Contents of <c>maiordomus-agent.json</c>.</summary>
/// <param name="AgentName">How this machine is called in chat; null uses the computer name.</param>
/// <param name="ProjectsRoot">Folder repositories are cloned into from chat; null uses <c>&lt;user profile&gt;/dev</c>.</param>
/// <param name="CloneLayout">Where under <paramref name="ProjectsRoot"/> a clone goes; null uses the default layout per host.</param>
internal sealed record AgentConfig(
    string? ServerUrl,
    string? Token,
    string ClaudePath,
    string? WorkingDirectory,
    string? Model,
    string? AgentName = null,
    string? ProjectsRoot = null,
    string? CloneLayout = null)
{
    public const string DefaultClaudePath = "claude";

    public static AgentConfig Empty { get; } = new(null, null, DefaultClaudePath, null, null);
}

internal sealed class AgentConfigException(string message) : Exception(message);
