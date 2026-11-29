using Maiordomus.Application.Common.Abstractions;

namespace Maiordomus.Host.Agents;

public static class AgentServiceExtensions
{
    /// <summary>The hub is a singleton: it holds the live connections of every user.</summary>
    public static IServiceCollection AddMaiordomusAgentRelay(this IServiceCollection services)
    {
        services.AddSingleton<AgentHub>();
        services.AddSingleton<IAgentRelay>(sp => sp.GetRequiredService<AgentHub>());
        services.AddHostedService<AgentHeartbeatService>();
        return services;
    }
}
