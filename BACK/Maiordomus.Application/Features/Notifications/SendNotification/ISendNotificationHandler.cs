namespace Maiordomus.Application.Features.Notifications.SendNotification;

public interface ISendNotificationHandler
{
    /// <summary>
    /// Pushes a short text from one of the user's local tools to the user's linked chat.
    /// <c>msnNotifyTextRequired</c> for blank text, <c>msnNotifyTextTooLong</c> past 1000 characters.
    /// </summary>
    Task<SendNotificationResponse> ExecuteAsync(CancellationToken ct, SendNotificationRequest request);
}
