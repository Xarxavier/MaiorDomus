namespace Maiordomus.Agent.Infrastructure.Config;

/// <summary>Contents of <c>maiordomus-agent.json</c>.</summary>
/// <param name="AgentName">How this machine is called in chat; null uses the computer name.</param>
internal sealed record AgentConfig(
    string? ServerUrl,
    string? Token,
    string ClaudePath,
    string? WorkingDirectory,
    string? Model,
    string? AgentName = null)
{
    public const string DefaultClaudePath = "claude";

    public static AgentConfig Empty { get; } = new(null, null, DefaultClaudePath, null, null);
}

internal sealed class AgentConfigException(string message) : Exception(message);
