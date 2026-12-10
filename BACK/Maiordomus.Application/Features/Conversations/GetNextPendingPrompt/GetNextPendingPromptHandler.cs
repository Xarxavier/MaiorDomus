using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations.BuildConversationContext;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;

/// <summary>
/// Claims the next prompt to send to the user's agent. At most one prompt per user is in flight
/// (<c>delivered</c>): the agent runs one Claude turn at a time and each turn may resume the session
/// the previous one reported, so sending ahead would resume a stale session. The prompt is claimed for a known machine:
/// it carries that machine's own Claude session (sessions are local files, one per machine), and for an agent that takes
/// context, what a new session must be told about the conversation.
/// </summary>
/// <param name="contextBuilder">Builds the context of <c>context</c> agents; without it (older tests) no context is sent.</param>
/// <param name="logger">Told, without any text, when a context could not be built; optional so older tests construct it bare.</param>
public sealed class GetNextPendingPromptHandler(
    IMaiordomusDb db,
    TimeProvider time,
    IBuildConversationContextHandler? contextBuilder = null,
    ILogger<GetNextPendingPromptHandler>? logger = null)
    : IGetNextPendingPromptHandler
{
    /// <summary>How long a prompt may stay in flight before it is failed and the queue moves on.</summary>
    public static readonly TimeSpan InFlightTimeout = TimeSpan.FromMinutes(10);

    public async Task<GetNextPendingPromptResponse> ExecuteAsync(CancellationToken ct, GetNextPendingPromptRequest request)
    {
        var now = time.GetUtcNow();
        var queue = await db.Set<ConversationMessage>()
            .AsTracking()
            .Where(m => m.UserId == request.UserId
                && m.Direction == ConversationMessageDirection.Inbound
                && (m.Status == ConversationMessageStatus.Pending || m.Status == ConversationMessageStatus.Delivered))
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToListAsync(ct);

        var timedOut = new List<ConversationMessage>();
        foreach (var inFlight in queue.Where(m => m.Status == ConversationMessageStatus.Delivered))
        {
            if (now - inFlight.DeliveredAt >= InFlightTimeout)
            {
                inFlight.Status = ConversationMessageStatus.Failed;
                timedOut.Add(inFlight);
            }
            else if (request.Reconnected)
            {
                // The connection that carried it is gone; the agent drops such prompts and expects them again.
                inFlight.Status = ConversationMessageStatus.Pending;
            }
        }

        ConversationMessage? next = null;
        if (!queue.Any(m => m.Status == ConversationMessageStatus.Delivered))
        {
            next = queue.FirstOrDefault(m => m.Status == ConversationMessageStatus.Pending);
            if (next is not null)
            {
                next.Status = ConversationMessageStatus.Delivered;
                next.DeliveredAt = now;
            }
        }

        await db.SaveChangesAsync(ct);

        var conversationIds = timedOut.Select(m => m.ConversationId).ToList();
        if (next is not null)
        {
            conversationIds.Add(next.ConversationId);
        }

        if (conversationIds.Count == 0)
        {
            return new GetNextPendingPromptResponse(null, []);
        }

        var conversations = await db.Set<Conversation>()
            .Where(c => c.UserId == request.UserId && conversationIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, ct);

        var prompt = next is null ? null : await PrepareAsync(ct, request, next, conversations[next.ConversationId]);
        var failed = timedOut
            .Select(m => new FailedPrompt(m.Id, conversations[m.ConversationId].Channel, conversations[m.ConversationId].ExternalChatId, m.ChannelMessageId))
            .ToList();
        return new GetNextPendingPromptResponse(prompt, failed);
    }

    /// <summary>
    /// The claimed prompt as the target machine gets it. Its session is that machine's row. For a <c>context</c> agent, a
    /// resumed session gets only the catch-up of turns other machines answered meanwhile (and is not resumed when they do not
    /// fit); the full context is built only for a run that starts a new session. A failure to build either never holds the
    /// prompt back: it goes out without them, and the failure is logged without any text.
    /// </summary>
    private async Task<PendingPrompt> PrepareAsync(CancellationToken ct, GetNextPendingPromptRequest request, ConversationMessage next, Conversation conversation)
    {
        var machine = BridgeRules.MachineNameOrDefault(request.Machine);
        var (sessionId, sessionTainted, lastTurnAt) = await SessionOfAsync(ct, conversation, machine);

        string? context = null;
        string? catchUp = null;
        var summaryDue = false;
        var resume = sessionId is not null;
        if (request.WantsContext && contextBuilder is not null)
        {
            try
            {
                if (resume)
                {
                    var missed = await contextBuilder.ExecuteAsync(ct, new BuildConversationContextRequest(
                        request.UserId, conversation.Id, next.Id, lastTurnAt, IncludeContext: false));
                    summaryDue = missed.SummaryDue;
                    catchUp = missed.CatchUp;
                    // Too much happened elsewhere for a catch-up: a fresh session with the whole context is cheaper and complete.
                    resume = !missed.Missed || missed.CatchUp is not null;
                }

                if (!resume)
                {
                    var built = await contextBuilder.ExecuteAsync(ct, new BuildConversationContextRequest(
                        request.UserId, conversation.Id, next.Id, IncludeContext: true));
                    context = built.Context;
                    summaryDue = built.SummaryDue;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger?.LogWarning("Building the conversation context for prompt {PromptId} failed ({Error}); it goes out without it.", next.Id, ex.GetType().Name);
                (context, catchUp, summaryDue) = (null, null, false);
                resume = sessionId is not null;
            }
        }

        return new PendingPrompt(
            next.Id,
            next.ConversationId,
            next.Text,
            resume ? sessionId : null,
            resume && sessionTainted,
            conversation.Channel,
            conversation.ExternalChatId,
            context,
            resume ? catchUp : null,
            summaryDue,
            // Without a context to fall back on, a context agent that does not find the session asks for the prompt again.
            RequeueOnMissingSession: request.WantsContext && resume && context is null);
    }

    /// <summary>
    /// The machine's session of the conversation and when it last answered. A conversation from before per-machine sessions
    /// still holds its one id in the legacy columns, with no session rows: that id (and its taint) is offered to whichever
    /// machine gets the prompt, without a catch-up, and nothing is written here. The first reply decides whether that machine
    /// had it (see the reply handler), so a claim given back (the machine left) strands nothing. If the id belonged to another
    /// machine, the agent finds no such session and starts a new one (with context, when it can).
    /// </summary>
    private async Task<(string? Id, bool Tainted, DateTimeOffset? LastTurnAt)> SessionOfAsync(CancellationToken ct, Conversation conversation, string machine)
    {
        var sessions = await db.Set<ConversationSession>()
            .Where(s => s.ConversationId == conversation.Id && s.UserId == conversation.UserId)
            .ToListAsync(ct);
        if (sessions.SingleOrDefault(s => s.Machine == machine) is { } session)
        {
            return (session.ClaudeSessionId, session.Tainted, session.LastTurnAt);
        }

        return sessions.Count == 0 && conversation.ClaudeSessionId is { } legacy
            ? (legacy, conversation.SessionTainted, null)
            : (null, false, null);
    }
}
