using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations.ConversationContext;
using Maiordomus.Application.Features.Memory.GetContext;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.BuildConversationContext;

public sealed class BuildConversationContextHandler(IMaiordomusDb db, IGetContextHandler memory) : IBuildConversationContextHandler
{
    /// <summary>Answered turns since the summary (or the reset) after which Claude is asked to update the summary.</summary>
    public const int SummaryDueAfterTurns = 10;

    /// <summary>
    /// Most messages read for the context. The renderer keeps the newest <see cref="ConversationContextRenderer.MaxTurns"/>
    /// turns; this only bounds the read when a conversation has many replies per prompt. A catch-up with more missed
    /// messages than this does not fit: the session starts fresh with the context.
    /// </summary>
    public const int DefaultMaxMessagesRead = 200;

    /// <summary>See <see cref="DefaultMaxMessagesRead"/>; settable so tests can reach the cap with a few messages.</summary>
    public int MaxMessagesRead { get; init; } = DefaultMaxMessagesRead;

    /// <summary>
    /// Characters of a stored message read from the database: the renderer shows at most
    /// <see cref="ConversationContextRenderer.MaxMessageLength"/>, so the rest of a long message is never materialized.
    /// </summary>
    public const int MaxTextRead = 2000;

    public async Task<BuildConversationContextResponse> ExecuteAsync(CancellationToken ct, BuildConversationContextRequest request)
    {
        var conversation = await db.Set<Conversation>()
            .SingleAsync(c => c.Id == request.ConversationId && c.UserId == request.UserId, ct);
        var resetAt = conversation.ResetAt;

        // A summary that covers only turns before the last reset (a save racing /new) belongs to the old conversation.
        var summary = await db.Set<ConversationSummary>()
            .SingleOrDefaultAsync(s => s.ConversationId == conversation.Id && s.UserId == request.UserId
                && (resetAt == null || s.CoversUntilAt > resetAt), ct);

        var context = request.IncludeContext ? await RenderContextAsync(ct, request, conversation, summary) : null;

        var summarizedUntil = Later(summary?.CoversUntilAt, resetAt);
        var turnsSinceSummary = await db.Set<ConversationMessage>()
            .CountAsync(m => m.UserId == request.UserId && m.ConversationId == conversation.Id
                && m.Direction == ConversationMessageDirection.Inbound && m.Status == ConversationMessageStatus.Answered
                && (summarizedUntil == null || m.CreatedAt > summarizedUntil), ct);

        var (missed, overCap) = request.CatchUpAfter is { } after ? await MissedAsync(ct, request, conversation, after) : ([], false);
        return new BuildConversationContextResponse(
            context,
            missed.Count > 0,
            missed.Count > 0 && !overCap ? ConversationContextRenderer.RenderCatchUp([.. missed.Select(ToContext)]) : null,
            turnsSinceSummary >= SummaryDueAfterTurns);
    }

    /// <summary>Memory, summary and the newest turns since the last reset (the current prompt is in flight, so not among them).</summary>
    private async Task<string> RenderContextAsync(CancellationToken ct, BuildConversationContextRequest request, Conversation conversation, ConversationSummary? summary)
    {
        var said = ConversationMessages.Said(db, request.UserId, conversation.Id, conversation.ResetAt);
        var newest = await Read(said.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Take(MaxMessagesRead))
            .ToListAsync(ct);
        newest.Reverse();
        var earlier = newest.Count < MaxMessagesRead ? 0 : await said.CountAsync(ct) - newest.Count;
        var memories = await memory.ExecuteAsync(ct, new GetContextRequest(request.UserId));

        return ConversationContextRenderer.RenderContext(new ContextInput(
            [.. memories.Items.Select(m => new ContextMemory(m.Id, m.Type, m.Title, m.Preview, m.Pinned))],
            memories.HasMore,
            summary is null ? null : new ContextSummary(summary.Text, summary.UpdatedAt, summary.CoversUntilAt),
            conversation.ResetAt ?? conversation.CreatedAt,
            [.. newest.Select(ToContext)],
            earlier));
    }

    /// <summary>
    /// Turns answered after <paramref name="after"/>: prompts answered since then and replies written since then. The resumed
    /// session's own last reply was recorded at <paramref name="after"/> exactly, so it is not among them. The newest
    /// <see cref="MaxMessagesRead"/>, oldest first; <c>OverCap</c> when there were more (then the catch-up does not fit).
    /// </summary>
    private async Task<(List<StoredText> Missed, bool OverCap)> MissedAsync(
        CancellationToken ct, BuildConversationContextRequest request, Conversation conversation, DateTimeOffset after)
    {
        var newest = await Read(ConversationMessages.Said(db, request.UserId, conversation.Id, conversation.ResetAt)
                .Where(m => m.Id != request.CurrentPromptId
                    && ((m.Direction == ConversationMessageDirection.Inbound && m.Status == ConversationMessageStatus.Answered && m.AnsweredAt > after)
                        || (m.Direction == ConversationMessageDirection.Outbound && m.CreatedAt > after)))
                .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
                .Take(MaxMessagesRead + 1))
            .ToListAsync(ct);
        var overCap = newest.Count > MaxMessagesRead;
        if (overCap)
        {
            newest.RemoveAt(newest.Count - 1);
        }

        newest.Reverse();
        return (newest, overCap);
    }

    /// <summary>Only what the renderer needs, with the text cut to <see cref="MaxTextRead"/> in the database.</summary>
    private static IQueryable<StoredText> Read(IQueryable<ConversationMessage> messages) =>
        messages.Select(m => new StoredText(
            m.Id,
            m.Direction,
            m.Status,
            m.CreatedAt,
            m.Tainted,
            m.Text.Length > MaxTextRead ? m.Text.Substring(0, MaxTextRead) : m.Text,
            m.Text.Length > MaxTextRead));

    private static ContextMessage ToContext(StoredText m) => new(
        m.Id,
        m.Direction == ConversationMessageDirection.Inbound,
        m.CreatedAt,
        m.Text,
        Withheld: ConversationMessages.IsWithheld(m.Direction, m.Tainted, m.Text),
        Answered: m.Status != ConversationMessageStatus.Failed || m.Direction == ConversationMessageDirection.Outbound,
        Truncated: m.Truncated);

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a > b ? a : b;

    private sealed record StoredText(
        Guid Id, ConversationMessageDirection Direction, ConversationMessageStatus Status, DateTimeOffset CreatedAt, bool Tainted, string Text, bool Truncated);
}
