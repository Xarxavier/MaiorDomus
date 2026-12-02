namespace Maiordomus.Application.Features.Telegram.DeleteTelegramTopics;

/// <param name="Key">One topic's key (compared normalized, see <c>WorkspaceProjects.NormalizeKey</c>); null for all of the user's topics.</param>
/// <param name="ThreadId">With <paramref name="Key"/>: delete only while the row still points at this thread, so a topic another event
/// already recreated is kept.</param>
public sealed record DeleteTelegramTopicsRequest(Guid UserId, string? Key = null, int? ThreadId = null);
