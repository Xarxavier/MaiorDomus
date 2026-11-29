using Maiordomus.Application.Features.Tokens.CreateToken;
using Maiordomus.Application.Features.Tokens.ListTokens;
using Maiordomus.Application.Features.Tokens.ResolveToken;
using Maiordomus.Application.Features.Tokens.RevokeToken;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Tokens;

public static class ServiceExtensions
{
    public static IServiceCollection AddTokensFeature(this IServiceCollection services)
    {
        services.AddScoped<ICreateTokenHandler, CreateTokenHandler>();
        services.AddScoped<IListTokensHandler, ListTokensHandler>();
        services.AddScoped<IRevokeTokenHandler, RevokeTokenHandler>();
        services.AddScoped<IResolveTokenHandler, ResolveTokenHandler>();
        return services;
    }
}
