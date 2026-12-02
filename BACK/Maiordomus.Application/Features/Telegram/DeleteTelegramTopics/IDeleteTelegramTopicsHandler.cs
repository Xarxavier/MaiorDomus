namespace Maiordomus.Application.Features.Telegram.DeleteTelegramTopics;

public interface IDeleteTelegramTopicsHandler
{
    /// <summary>
    /// Forgets the user's stored topics: all of them, or only the one of <see cref="DeleteTelegramTopicsRequest.Key"/>
    /// (and, with <see cref="DeleteTelegramTopicsRequest.ThreadId"/>, only while it still points at that thread).
    /// </summary>
    Task<DeleteTelegramTopicsResponse> ExecuteAsync(CancellationToken ct, DeleteTelegramTopicsRequest request);
}
