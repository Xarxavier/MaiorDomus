namespace Maiordomus.Application.Features.Notifications.SendNotification;

/// <param name="Delivered">False when the user has no linked chat or the channel refused the message.</param>
public sealed record SendNotificationResponse(bool Delivered);
