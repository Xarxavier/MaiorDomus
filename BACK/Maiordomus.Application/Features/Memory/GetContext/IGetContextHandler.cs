namespace Maiordomus.Application.Features.Memory.GetContext;

public interface IGetContextHandler
{
    /// <summary>
    /// What a new session should know first: the caller's pinned memories, then the most recently
    /// updated ones, as previews within a small item and character budget.
    /// </summary>
    Task<GetContextResponse> ExecuteAsync(CancellationToken ct, GetContextRequest request);
}
