namespace Maiordomus.Host.Endpoints.Telegram;

public static class TelegramEndpoints
{
    public static RouteGroupBuilder MapTelegram(this RouteGroupBuilder api)
    {
        api.MapCreateLinkCode();
        api.MapUnlinkTelegram();
        return api;
    }
}
