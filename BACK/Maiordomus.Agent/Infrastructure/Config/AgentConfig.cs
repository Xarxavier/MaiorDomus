namespace Maiordomus.Agent.Infrastructure.Config;

/// <summary>Contents of <c>maiordomus-agent.json</c>.</summary>
internal sealed record AgentConfig(
    string? ServerUrl,
    string? Token,
    string ClaudePath,
    string? WorkingDirectory,
    string? Model)
{
    public const string DefaultClaudePath = "claude";

    public static AgentConfig Empty { get; } = new(null, null, DefaultClaudePath, null, null);
}

internal sealed class AgentConfigException(string message) : Exception(message);
