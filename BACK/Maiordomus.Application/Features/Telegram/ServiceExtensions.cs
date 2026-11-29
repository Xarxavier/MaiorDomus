using Maiordomus.Application.Features.Telegram.CreateLinkCode;
using Maiordomus.Application.Features.Telegram.GetTelegramChat;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Maiordomus.Application.Features.Telegram.SetDashboardMessage;
using Maiordomus.Application.Features.Telegram.UnlinkTelegram;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Telegram;

public static class ServiceExtensions
{
    public static IServiceCollection AddTelegramFeature(this IServiceCollection services)
    {
        services.AddScoped<ICreateLinkCodeHandler, CreateLinkCodeHandler>();
        services.AddScoped<ILinkTelegramChatHandler, LinkTelegramChatHandler>();
        services.AddScoped<IResolveTelegramChatHandler, ResolveTelegramChatHandler>();
        services.AddScoped<IGetTelegramChatHandler, GetTelegramChatHandler>();
        services.AddScoped<IUnlinkTelegramHandler, UnlinkTelegramHandler>();
        services.AddScoped<ISetDashboardMessageHandler, SetDashboardMessageHandler>();
        return services;
    }
}
