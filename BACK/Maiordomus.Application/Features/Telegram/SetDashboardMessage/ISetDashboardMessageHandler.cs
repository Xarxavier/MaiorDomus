namespace Maiordomus.Application.Features.Telegram.SetDashboardMessage;

public interface ISetDashboardMessageHandler
{
    /// <summary>Remembers which bot message is the user's live dashboard, so later updates edit it in place.</summary>
    Task<SetDashboardMessageResponse> ExecuteAsync(CancellationToken ct, SetDashboardMessageRequest request);
}
