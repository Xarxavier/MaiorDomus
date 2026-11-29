namespace Maiordomus.Application.Features.Telegram;

public static class TelegramLinkCodes
{
    /// <summary>Codes are uppercase; people retype them by hand in any case and with stray spaces.</summary>
    public static string Normalize(string code) => code.Trim().ToUpperInvariant();
}
