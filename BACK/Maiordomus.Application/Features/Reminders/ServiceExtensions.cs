using Maiordomus.Application.Features.Reminders.CompleteReminder;
using Maiordomus.Application.Features.Reminders.CreateReminder;
using Maiordomus.Application.Features.Reminders.DispatchDueReminders;
using Maiordomus.Application.Features.Reminders.ListReminders;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Reminders;

public static class ServiceExtensions
{
    public static IServiceCollection AddRemindersFeature(this IServiceCollection services)
    {
        services.AddScoped<ICreateReminderHandler, CreateReminderHandler>();
        services.AddScoped<IListRemindersHandler, ListRemindersHandler>();
        services.AddScoped<ICompleteReminderHandler, CompleteReminderHandler>();
        services.AddScoped<IDispatchDueRemindersHandler, DispatchDueRemindersHandler>();
        return services;
    }
}
