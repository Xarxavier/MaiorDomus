using Maiordomus.Application.Features.Workspace.GetAgentState;
using Maiordomus.Application.Features.Workspace.GetSelection;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Maiordomus.Application.Features.Workspace.SetAsleep;
using Maiordomus.Application.Features.Workspace.SetEchoPrompts;
using Maiordomus.Application.Features.Workspace.SetWorkEnabled;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Workspace;

public static class ServiceExtensions
{
    public static IServiceCollection AddWorkspaceFeature(this IServiceCollection services)
    {
        services.AddScoped<IGetSelectionHandler, GetSelectionHandler>();
        services.AddScoped<ISaveSelectionHandler, SaveSelectionHandler>();
        services.AddScoped<ISetWorkEnabledHandler, SetWorkEnabledHandler>();
        services.AddScoped<ISetAsleepHandler, SetAsleepHandler>();
        services.AddScoped<ISetEchoPromptsHandler, SetEchoPromptsHandler>();
        services.AddScoped<IGetAgentStateHandler, GetAgentStateHandler>();
        return services;
    }
}
