using Maiordomus.Application.Features.Auth.GetMe;
using Maiordomus.Application.Features.Auth.RequestLoginCode;
using Maiordomus.Application.Features.Auth.VerifyLoginCode;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Auth;

public static class ServiceExtensions
{
    public static IServiceCollection AddAuthFeature(this IServiceCollection services)
    {
        services.AddScoped<IRequestLoginCodeHandler, RequestLoginCodeHandler>();
        services.AddScoped<IVerifyLoginCodeHandler, VerifyLoginCodeHandler>();
        services.AddScoped<IGetMeHandler, GetMeHandler>();
        return services;
    }
}
