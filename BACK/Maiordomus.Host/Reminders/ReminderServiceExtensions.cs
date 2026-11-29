using Maiordomus.Application.Common.Abstractions;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Maiordomus.Host.Reminders;

public static class ReminderServiceExtensions
{
    /// <summary>
    /// Registers the due-reminder worker and, only when no channel adapter registered an
    /// <see cref="IUserNotifier"/>, the logging fallback. Call it after every channel adapter.
    /// </summary>
    public static IServiceCollection AddMaiordomusReminderDispatch(this IServiceCollection services)
    {
        services.TryAddSingleton<IUserNotifier, LogUserNotifier>();
        services.AddHostedService<ReminderDispatchWorker>();
        return services;
    }
}
