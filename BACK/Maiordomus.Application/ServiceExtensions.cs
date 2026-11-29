using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application;

public static class ServiceExtensions
{
    /// <summary>Registers every use-case handler (scoped) and the clock they read time from.</summary>
    public static IServiceCollection AddMaiordomusApplication(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        return services;
    }
}
