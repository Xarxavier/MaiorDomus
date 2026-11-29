using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Terminal;

public static class ServiceExtensions
{
    /// <summary>
    /// A singleton: it holds the pending actions waiting for the user's confirmation. It needs the agent
    /// relay, the chat confirmations and the notifier, which the Host and the chat adapter register.
    /// </summary>
    public static IServiceCollection AddTerminalFeature(this IServiceCollection services)
    {
        services.AddSingleton<TerminalActions>();
        return services;
    }
}
