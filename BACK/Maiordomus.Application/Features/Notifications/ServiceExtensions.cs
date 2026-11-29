using Maiordomus.Application.Features.Notifications.SendNotification;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Notifications;

public static class ServiceExtensions
{
    public static IServiceCollection AddNotificationsFeature(this IServiceCollection services)
    {
        services.AddScoped<ISendNotificationHandler, SendNotificationHandler>();
        return services;
    }
}
