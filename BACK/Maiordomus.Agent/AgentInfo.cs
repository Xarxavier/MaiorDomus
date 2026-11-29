using System.Reflection;

namespace Maiordomus.Agent;

internal static class AgentInfo
{
    /// <summary>Version reported in the hello frame; build metadata (+commit) is stripped.</summary>
    public static string Version { get; } =
        (typeof(AgentInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0")
        .Split('+')[0];
}
