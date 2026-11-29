using Maiordomus.Application.Features.Memory.DeleteObservation;
using Maiordomus.Application.Features.Memory.GetContext;
using Maiordomus.Application.Features.Memory.GetObservation;
using Maiordomus.Application.Features.Memory.PinObservation;
using Maiordomus.Application.Features.Memory.SaveObservation;
using Maiordomus.Application.Features.Memory.SearchObservations;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Memory;

public static class ServiceExtensions
{
    /// <summary>Memory use cases. The <c>IObservationSearch</c> port is registered by the persistence adapter.</summary>
    public static IServiceCollection AddMemoryFeature(this IServiceCollection services)
    {
        services.AddScoped<ISaveObservationHandler, SaveObservationHandler>();
        services.AddScoped<ISearchObservationsHandler, SearchObservationsHandler>();
        services.AddScoped<IGetObservationHandler, GetObservationHandler>();
        services.AddScoped<IGetContextHandler, GetContextHandler>();
        services.AddScoped<IDeleteObservationHandler, DeleteObservationHandler>();
        services.AddScoped<IPinObservationHandler, PinObservationHandler>();
        return services;
    }
}
