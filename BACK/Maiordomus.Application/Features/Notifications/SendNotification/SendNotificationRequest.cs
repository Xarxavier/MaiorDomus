namespace Maiordomus.Application.Features.Notifications.SendNotification;

public sealed record SendNotificationRequest(Guid UserId, string? Text);
