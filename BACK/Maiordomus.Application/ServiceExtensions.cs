using Maiordomus.Application.Common.Security;
using Maiordomus.Application.Features.Auth;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Invitations;
using Maiordomus.Application.Features.Telegram;
using Maiordomus.Application.Features.Memory;
using Maiordomus.Application.Features.Tokens;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application;

public static class ServiceExtensions
{
    /// <summary>Registers every use-case handler (scoped) and the clock they read time from.</summary>
    public static IServiceCollection AddMaiordomusApplication(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ISecretGenerator, SecretGenerator>();
        services.AddAuthFeature();
        services.AddInvitationsFeature();
        services.AddTokensFeature();
        services.AddConversationsFeature();
        services.AddTelegramFeature();
        services.AddMemoryFeature();
        return services;
    }
}
