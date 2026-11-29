using System.Collections.Concurrent;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.RecordAgentError;
using Maiordomus.Application.Features.Conversations.RecordAgentReply;

namespace Maiordomus.Host.Agents;

/// <summary>
/// Tracks the live agent connection of each user and moves prompts and replies between the queue and
/// the agent. One connection per user (a new one replaces the old) and one prompt in flight per user;
/// the queue itself lives in the database, so nothing is lost when the server or the agent restarts.
/// Every frame is attributed to the user of the token that opened the socket, never to ids in the frame.
/// </summary>
public sealed class AgentHub(
    IServiceScopeFactory scopes,
    IEnumerable<IChatChannel> channels,
    TimeProvider time,
    ILogger<AgentHub> logger) : IAgentRelay
{
    public const string ReplacedReason = "Replaced by a newer agent connection";
    public const string TimedOutText = "Your agent did not answer within 10 minutes, so I stopped waiting. Please send your message again.";
    public const string AgentErrorText = "Your agent could not answer this message. Please try again.";

    private readonly ConcurrentDictionary<Guid, IAgentSocket> _connections = new();
    private readonly ConcurrentDictionary<Guid, Presence> _presence = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _pumpLocks = new();
    private readonly Dictionary<string, IChatChannel> _channels = channels.ToDictionary(c => c.Name);

    public AgentPresence GetPresence(Guid userId) =>
        _presence.TryGetValue(userId, out var presence)
            ? new AgentPresence(_connections.ContainsKey(userId), presence.LastSeenAt, presence.AgentVersion)
            : new AgentPresence(false, null, null);

    public async Task ConnectAsync(Guid userId, IAgentSocket socket, CancellationToken ct)
    {
        IAgentSocket? previous = null;
        _connections.AddOrUpdate(userId, socket, (_, existing) =>
        {
            previous = existing;
            return socket;
        });
        Touch(userId, agentVersion: null);
        logger.LogInformation("Agent of user {UserId} connected.", userId);

        if (previous is not null && !ReferenceEquals(previous, socket))
        {
            await CloseQuietlyAsync(previous, ReplacedReason, ct);
        }

        // Whatever was in flight went out on a connection that is gone; the agent expects it again.
        await PumpAsync(userId, reconnected: true, ct);
    }

    public Task DisconnectAsync(Guid userId, IAgentSocket socket)
    {
        // Only the current socket counts: a replaced one closing late must not mark the user offline.
        if (((ICollection<KeyValuePair<Guid, IAgentSocket>>)_connections).Remove(new KeyValuePair<Guid, IAgentSocket>(userId, socket)))
        {
            Touch(userId, agentVersion: null);
            logger.LogInformation("Agent of user {UserId} disconnected.", userId);
        }

        return Task.CompletedTask;
    }

    public async Task HandleFrameAsync(Guid userId, IAgentSocket socket, string json, CancellationToken ct)
    {
        if (!IsCurrent(userId, socket))
        {
            return;
        }

        var frame = AgentProtocol.Parse(json);
        if (frame is null)
        {
            logger.LogWarning("Ignored an unknown or malformed frame from the agent of user {UserId}.", userId);
            return;
        }

        Touch(userId, (frame as AgentHelloFrame)?.AgentVersion);
        switch (frame)
        {
            case AgentReplyFrame reply:
                await HandleReplyAsync(userId, reply, ct);
                await PumpAsync(userId, reconnected: false, ct);
                break;
            case AgentErrorFrame error:
                await HandleErrorAsync(userId, error, ct);
                await PumpAsync(userId, reconnected: false, ct);
                break;
        }
    }

    public async Task<bool> PromptQueuedAsync(Guid userId, CancellationToken ct)
    {
        if (!_connections.ContainsKey(userId))
        {
            return false;
        }

        await PumpAsync(userId, reconnected: false, ct);
        return true;
    }

    public async Task ResetAsync(Guid userId, Guid conversationId, CancellationToken ct)
    {
        if (_connections.TryGetValue(userId, out var socket))
        {
            await SendQuietlyAsync(userId, socket, AgentProtocol.Reset(conversationId), ct);
        }
    }

    /// <summary>
    /// Heartbeat: pings every agent (the agent answers pong, which refreshes last seen) and re-checks
    /// each queue so a prompt stuck past the in-flight timeout is failed and the next one goes out.
    /// </summary>
    public async Task TickAsync(CancellationToken ct)
    {
        foreach (var (userId, socket) in _connections.ToArray())
        {
            await SendQuietlyAsync(userId, socket, AgentProtocol.Ping(), ct);
            await PumpAsync(userId, reconnected: false, ct);
        }
    }

    private async Task HandleReplyAsync(Guid userId, AgentReplyFrame reply, CancellationToken ct)
    {
        RecordAgentReplyResponse? recorded;
        await using (var scope = scopes.CreateAsyncScope())
        {
            recorded = await scope.ServiceProvider.GetRequiredService<IRecordAgentReplyHandler>()
                .ExecuteAsync(ct, new RecordAgentReplyRequest(userId, reply.Id, reply.Text, reply.SessionId));
        }

        if (recorded is null)
        {
            logger.LogWarning("Ignored a reply of the agent of user {UserId} to prompt {PromptId}: unknown or already answered.", userId, reply.Id);
            return;
        }

        await DeliverAsync(recorded.Channel, recorded.ExternalChatId, recorded.Text, ct);
    }

    private async Task HandleErrorAsync(Guid userId, AgentErrorFrame error, CancellationToken ct)
    {
        RecordAgentErrorResponse? recorded;
        await using (var scope = scopes.CreateAsyncScope())
        {
            recorded = await scope.ServiceProvider.GetRequiredService<IRecordAgentErrorHandler>()
                .ExecuteAsync(ct, new RecordAgentErrorRequest(userId, error.Id));
        }

        if (recorded is null)
        {
            return;
        }

        // The code is a stable msn* value, never Claude output, so it is safe to log.
        logger.LogInformation("Agent of user {UserId} failed prompt {PromptId}: {Code}.", userId, error.Id, error.Message);
        await DeliverAsync(recorded.Channel, recorded.ExternalChatId, AgentErrorText, ct);
    }

    /// <summary>Sends the next prompt if none is in flight. Serialized per user so two triggers never claim twice.</summary>
    private async Task PumpAsync(Guid userId, bool reconnected, CancellationToken ct)
    {
        var gate = _pumpLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!_connections.TryGetValue(userId, out var socket))
            {
                return;
            }

            GetNextPendingPromptResponse next;
            await using (var scope = scopes.CreateAsyncScope())
            {
                next = await scope.ServiceProvider.GetRequiredService<IGetNextPendingPromptHandler>()
                    .ExecuteAsync(ct, new GetNextPendingPromptRequest(userId, reconnected));
            }

            foreach (var failed in next.TimedOut)
            {
                logger.LogWarning("Prompt {PromptId} of user {UserId} timed out in flight.", failed.Id, userId);
                await DeliverAsync(failed.Channel, failed.ExternalChatId, TimedOutText, ct);
            }

            if (next.Prompt is { } prompt)
            {
                // A failed send leaves the prompt in flight; the next connection sends it again.
                await SendQuietlyAsync(userId, socket, AgentProtocol.Prompt(prompt.Id, prompt.ConversationId, prompt.Text, prompt.SessionId), ct);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task DeliverAsync(string channelName, string externalChatId, string text, CancellationToken ct)
    {
        if (!_channels.TryGetValue(channelName, out var channel))
        {
            logger.LogWarning("No chat channel '{Channel}' is configured; a message could not be delivered.", channelName);
            return;
        }

        if (!await channel.SendAsync(externalChatId, text, ct))
        {
            logger.LogWarning("Delivering a message on channel '{Channel}' failed.", channelName);
        }
    }

    private bool IsCurrent(Guid userId, IAgentSocket socket) =>
        _connections.TryGetValue(userId, out var current) && ReferenceEquals(current, socket);

    private void Touch(Guid userId, string? agentVersion) =>
        _presence.AddOrUpdate(
            userId,
            _ => new Presence(time.GetUtcNow(), agentVersion),
            (_, existing) => new Presence(time.GetUtcNow(), agentVersion ?? existing.AgentVersion));

    private async Task SendQuietlyAsync(Guid userId, IAgentSocket socket, string json, CancellationToken ct)
    {
        try
        {
            await socket.SendAsync(json, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The receive loop sees the broken socket and disconnects it.
            logger.LogWarning(ex, "Sending to the agent of user {UserId} failed.", userId);
        }
    }

    private async Task CloseQuietlyAsync(IAgentSocket socket, string reason, CancellationToken ct)
    {
        try
        {
            await socket.CloseAsync(reason, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Closing a replaced agent connection failed.");
        }
    }

    private sealed record Presence(DateTimeOffset LastSeenAt, string? AgentVersion);
}
