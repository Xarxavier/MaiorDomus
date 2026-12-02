using Maiordomus.Application.Features.Vault.GetVault;
using Maiordomus.Application.Features.Vault.SaveVault;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Vault;

public static class ServiceExtensions
{
    public static IServiceCollection AddVaultFeature(this IServiceCollection services)
    {
        services.AddScoped<IGetVaultHandler, GetVaultHandler>();
        services.AddScoped<ISaveVaultHandler, SaveVaultHandler>();
        return services;
    }
}
