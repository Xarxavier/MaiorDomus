using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Exceptions;

namespace Maiordomus.Application.Features.Notifications.SendNotification;

public sealed class SendNotificationHandler(IUserNotifier notifier) : ISendNotificationHandler
{
    /// <summary>A notice, not a document: long output belongs in the terminal, not in a chat ping.</summary>
    public const int MaxTextLength = 1000;

    /// <summary>Marks the message as coming from a local tool, so it is never mistaken for an assistant answer.</summary>
    public const string Prefix = "🔔 ";

    public async Task<SendNotificationResponse> ExecuteAsync(CancellationToken ct, SendNotificationRequest request)
    {
        var text = request.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            throw new BusinessException(ErrorCodes.NotifyTextRequired);
        }

        if (text.Length > MaxTextLength)
        {
            throw new BusinessException(ErrorCodes.NotifyTextTooLong);
        }

        return new SendNotificationResponse(await notifier.NotifyAsync(request.UserId, Prefix + text, ct));
    }
}
