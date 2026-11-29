using Maiordomus.Application.Features.Invitations.CreateInvitation;
using Maiordomus.Application.Features.Invitations.ListInvitations;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Invitations;

public static class ServiceExtensions
{
    public static IServiceCollection AddInvitationsFeature(this IServiceCollection services)
    {
        services.AddScoped<ICreateInvitationHandler, CreateInvitationHandler>();
        services.AddScoped<IListInvitationsHandler, ListInvitationsHandler>();
        return services;
    }
}
