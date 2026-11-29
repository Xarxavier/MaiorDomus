namespace Maiordomus.Application.Features.Telegram.UnlinkTelegram;

public interface IUnlinkTelegramHandler
{
    /// <summary>Removes the user's chat link. Idempotent: unlinking twice is not an error.</summary>
    Task<UnlinkTelegramResponse> ExecuteAsync(CancellationToken ct, UnlinkTelegramRequest request);
}
