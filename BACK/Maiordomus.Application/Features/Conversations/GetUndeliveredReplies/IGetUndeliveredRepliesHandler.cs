namespace Maiordomus.Application.Features.Conversations.GetUndeliveredReplies;

public interface IGetUndeliveredRepliesHandler
{
    /// <summary>
    /// Gives up undelivered replies older than <see cref="GetUndeliveredRepliesHandler.MaxAge"/> (they become
    /// <c>failed</c>) and returns, per user, the oldest one still undelivered.
    /// </summary>
    Task<GetUndeliveredRepliesResponse> ExecuteAsync(CancellationToken ct, GetUndeliveredRepliesRequest request);
}
