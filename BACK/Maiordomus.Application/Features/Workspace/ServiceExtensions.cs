using Maiordomus.Application.Features.Workspace.GetSelection;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Workspace;

public static class ServiceExtensions
{
    public static IServiceCollection AddWorkspaceFeature(this IServiceCollection services)
    {
        services.AddScoped<IGetSelectionHandler, GetSelectionHandler>();
        services.AddScoped<ISaveSelectionHandler, SaveSelectionHandler>();
        return services;
    }
}
