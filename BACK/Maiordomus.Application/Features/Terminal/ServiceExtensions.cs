using Maiordomus.Application.Common.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Terminal;

public static class ServiceExtensions
{
    /// <summary>
    /// Singletons: the actions hold the pending confirmations, the outbox serializes the sends to each tab. They need
    /// the agent relay, the chat confirmations, the notifier and the delivery notices, which the Host and the chat adapter register.
    /// </summary>
    public static IServiceCollection AddTerminalFeature(this IServiceCollection services)
    {
        services.AddSingleton<TerminalOutbox>();
        services.AddSingleton<TerminalActions>();
        services.AddSingleton<ITerminalUpdateNotices>(sp => sp.GetRequiredService<TerminalActions>());
        return services;
    }
}
