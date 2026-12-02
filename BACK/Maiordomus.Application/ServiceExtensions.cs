using Maiordomus.Application.Common.Security;
using Maiordomus.Application.Features.Auth;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Invitations;
using Maiordomus.Application.Features.Telegram;
using Maiordomus.Application.Features.Memory;
using Maiordomus.Application.Features.Tokens;
using Maiordomus.Application.Features.Notes;
using Maiordomus.Application.Features.Reminders;
using Maiordomus.Application.Features.Finance;
using Maiordomus.Application.Features.Notifications;
using Maiordomus.Application.Features.Workspace;
using Maiordomus.Application.Features.Terminal;
using Maiordomus.Application.Features.Vault;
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
        services.AddNotesFeature();
        services.AddRemindersFeature();
        services.AddFinanceFeature();
        services.AddWorkspaceFeature();
        services.AddNotificationsFeature();
        services.AddTerminalFeature();
        services.AddVaultFeature();
        return services;
    }
}
