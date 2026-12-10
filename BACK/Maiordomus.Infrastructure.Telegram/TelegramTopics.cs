using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Telegram.DeleteTelegramTopics;
using Maiordomus.Application.Features.Telegram.GetTelegramTopics;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Maiordomus.Application.Features.Telegram.SaveTelegramTopic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// Topic mode: when the bot has topics enabled for private chats (BotFather), each user's chat gets one topic
/// for the assistant and one per project, created on first use and remembered (<c>telegram_topics</c>). Every
/// message the bot sends in topic mode goes through here, so a topic the user deleted is created again. Without
/// topic mode nothing here is used and the chat works as one conversation, as before. A singleton: topic creation
/// is serialized per user so two events never create the same topic twice.
/// </summary>
public sealed class TelegramTopics(ITelegramApi telegram, ITelegramBotInfo botInfo, IServiceScopeFactory scopes, TimeProvider time, ILogger<TelegramTopics> logger)
{
    /// <summary>After a failed creation of the assistant's topic, eager attempts for that user wait this long (each one is a Telegram call).</summary>
    public static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(5);

    /// <summary>How often, at most, the assistant's stored topic is checked (reopened) on a user's updates.</summary>
    public static readonly TimeSpan AliveCheckInterval = TimeSpan.FromMinutes(10);

    /// <summary>
    /// A check re-creates a user's assistant topic at most once in this window: should Telegram ever report a live topic as
    /// gone, the bot would otherwise make a new topic on every check. Within it the stored topic is kept (a send still heals it).
    /// </summary>
    public static readonly TimeSpan RecreateWindow = TimeSpan.FromDays(1);

    /// <summary>How long the buttons of a <c>/topics_reset</c> confirmation stay valid.</summary>
    public static readonly TimeSpan ResetConfirmationTime = TimeSpan.FromMinutes(2);

    /// <summary>The longest flood-control wait honored while deleting topics; Telegram's <c>retry_after</c> is capped to it.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    /// <summary>Attempts per topic when <c>deleteForumTopic</c> keeps hitting flood control.</summary>
    public const int DeleteAttempts = 3;

    public const string AssistantTitle = "🏠 Asistente";
    public const string ProjectIcon = "📁 ";

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<(Guid UserId, string Key), DateTimeOffset> _failedAt = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _checkedAt = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _recreatedAt = new();
    private readonly ConcurrentDictionary<Guid, (string Key, DateTimeOffset ExpiresAt)> _pendingResets = new();

    public Task<bool> EnabledAsync(CancellationToken ct) => telegram.TopicsEnabledAsync(ct);

    public async Task<IReadOnlyList<TelegramTopicItem>> ListAsync(Guid userId, long chatId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IGetTelegramTopicsHandler>()
            .ExecuteAsync(ct, new GetTelegramTopicsRequest(userId, chatId))).Topics;
    }

    public async Task<TelegramTopicItem?> FindByThreadAsync(Guid userId, long chatId, int threadId, CancellationToken ct) =>
        (await ListAsync(userId, chatId, ct)).FirstOrDefault(t => t.ThreadId == threadId);

    /// <summary>The topic of this key, compared normalized (<see cref="WorkspaceProjects.NormalizeKey"/>): case and remote form never split a project.</summary>
    public async Task<TelegramTopicItem?> FindAsync(Guid userId, long chatId, string key, CancellationToken ct)
    {
        var normalized = WorkspaceProjects.NormalizeKey(key);
        return (await ListAsync(userId, chatId, ct)).FirstOrDefault(t => WorkspaceProjects.NormalizeKey(t.Key) == normalized);
    }

    /// <summary>The topic of this key, created when the chat has none yet. Null when it cannot be created.</summary>
    public async Task<TelegramTopicItem?> EnsureAsync(Guid userId, long chatId, string key, string title, CancellationToken ct) =>
        await FindAsync(userId, chatId, key, ct) ?? (await CreateAsync(userId, chatId, key, title, replacing: null, ct)).Topic;

    /// <summary>
    /// The assistant's topic, created when the chat has none yet. With <paramref name="eager"/> (callers that run on
    /// every update) nothing is created while a failed creation of it is less than <see cref="FailureCooldown"/> old.
    /// </summary>
    public async Task<TopicCreation> EnsureAssistantAsync(Guid userId, long chatId, bool eager, CancellationToken ct)
    {
        if (await FindAsync(userId, chatId, WorkspaceProjects.AssistantKey, ct) is { } stored)
        {
            return new TopicCreation(stored, Attempted: false);
        }

        return eager && InCooldown((userId, WorkspaceProjects.AssistantKey))
            ? new TopicCreation(null, Attempted: false)
            : await CreateAsync(userId, chatId, WorkspaceProjects.AssistantKey, AssistantTitle, replacing: null, ct);
    }

    /// <summary>
    /// The assistant's topic, made sure it is still usable: created when there is none (as <see cref="EnsureAssistantAsync"/>),
    /// otherwise reopened in Telegram (<c>reopenForumTopic</c>), which also reveals a topic the user deleted; that one is
    /// forgotten and created again. The check runs at most once per <see cref="AliveCheckInterval"/> per user, or always with
    /// <paramref name="force"/> (which also ignores the creation cooldown). A failing check keeps the stored topic: the
    /// self-healing send still recreates it if it turns out to be gone.
    /// </summary>
    public async Task<TopicCreation> EnsureAssistantAliveAsync(Guid userId, long chatId, bool force, CancellationToken ct)
    {
        var ensured = await EnsureAssistantAsync(userId, chatId, eager: !force, ct);
        if (ensured is not { Topic: { } topic, Created: false })
        {
            return ensured;
        }

        var now = time.GetUtcNow();
        if (!force && _checkedAt.TryGetValue(userId, out var checkedAt) && now - checkedAt < AliveCheckInterval)
        {
            return ensured;
        }

        _checkedAt[userId] = now;
        bool exists;
        try
        {
            exists = await telegram.ReopenTopicAsync(chatId, topic.ThreadId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Checking the assistant topic of chat {ChatId} failed; keeping it.", chatId);
            return ensured;
        }

        if (exists)
        {
            return ensured;
        }

        if (_recreatedAt.TryGetValue(userId, out var recreatedAt) && now - recreatedAt < RecreateWindow)
        {
            logger.LogWarning("The assistant topic of chat {ChatId} was reported gone again within a day of re-creating it; keeping it.", chatId);
            return ensured;
        }

        _recreatedAt[userId] = now;
        logger.LogInformation("The assistant topic of chat {ChatId} is gone; forgetting it and creating it again.", chatId);
        await ForgetAsync(userId, topic, ct);
        return await CreateAsync(userId, chatId, WorkspaceProjects.AssistantKey, AssistantTitle, topic, ct);
    }

    /// <summary>A failure younger than <see cref="FailureCooldown"/>; older ones are dropped here.</summary>
    private bool InCooldown((Guid UserId, string Key) key)
    {
        if (!_failedAt.TryGetValue(key, out var failedAt))
        {
            return false;
        }

        if (time.GetUtcNow() - failedAt < FailureCooldown)
        {
            return true;
        }

        _failedAt.TryRemove(KeyValuePair.Create(key, failedAt));
        return false;
    }

    /// <summary>Remembers the PC (and tab) chosen for a project's topic.</summary>
    public async Task SetTargetAsync(Guid userId, long chatId, TelegramTopicItem topic, string? machine, string? tabId, CancellationToken ct)
    {
        if (topic.Machine == machine && topic.TabId == tabId)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISaveTelegramTopicHandler>().ExecuteAsync(ct,
            new SaveTelegramTopicRequest(userId, chatId, topic.Key, topic.ThreadId, topic.Title, machine, tabId));
    }

    /// <summary>
    /// Sends text (split to the message limit) into the topic of this key, creating it when needed. When Telegram says
    /// the stored topic is gone (the user deleted it), that mapping is dropped and the topic is created once more before
    /// the send is retried; the last chunk carries the buttons. Without a topic the text goes to the chat itself, so
    /// nothing is lost. Returns the id of the last message.
    /// </summary>
    public Task<int> SendAsync(Guid userId, long chatId, string key, string title, string text, TelegramKeyboard? keyboard, CancellationToken ct) =>
        SendToTopicAsync(userId, chatId, key, title, thread => SendChunksAsync(chatId, thread, text, keyboard, ct), ct);

    /// <summary>As <see cref="SendAsync"/>, for one message with a quoted part (<see cref="ITelegramApi.SendQuotedMessageAsync"/>).</summary>
    public Task<int> SendQuotedAsync(Guid userId, long chatId, string key, string title, TelegramQuotedText message, CancellationToken ct) =>
        SendToTopicAsync(userId, chatId, key, title, thread => telegram.SendQuotedMessageAsync(chatId, thread, message, ct), ct);

    /// <summary>Sends into the topic of this key, created when needed, and once more into a new one when it turns out deleted.</summary>
    private async Task<int> SendToTopicAsync(Guid userId, long chatId, string key, string title, Func<int?, Task<int>> send, CancellationToken ct)
    {
        var topic = await EnsureAsync(userId, chatId, key, title, ct);
        try
        {
            return await send(topic?.ThreadId);
        }
        catch (TelegramTopicGoneException) when (topic is not null)
        {
            logger.LogInformation("A topic of chat {ChatId} is gone; forgetting it and creating it again.", chatId);
            await ForgetAsync(userId, topic, ct);
            var again = (await CreateAsync(userId, chatId, key, title, topic, ct)).Topic;
            return await send(again?.ThreadId);
        }
    }

    /// <summary>
    /// <c>/topics_reset</c>, first step: a fresh confirmation key for the buttons, valid for
    /// <see cref="ResetConfirmationTime"/>. A newer request replaces the older one, whose buttons stop working.
    /// </summary>
    public string RequestReset(Guid userId)
    {
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        _pendingResets[userId] = (key, time.GetUtcNow() + ResetConfirmationTime);
        return key;
    }

    /// <summary>
    /// Consumes the user's pending reset when <paramref name="key"/> is its key and it has not expired. False for an
    /// expired, replaced, already used or forged key: a button press confirms a reset at most once.
    /// </summary>
    public bool TryConfirmReset(Guid userId, string key)
    {
        if (!_pendingResets.TryGetValue(userId, out var pending) || pending.Key != key)
        {
            return false;
        }

        // Removed whatever the outcome: an expired request is of no further use, and two presses race for one removal.
        return _pendingResets.TryRemove(KeyValuePair.Create(userId, pending)) && time.GetUtcNow() < pending.ExpiresAt;
    }

    /// <summary>Drops the user's pending reset when <paramref name="key"/> is its key (the cancel button).</summary>
    public void CancelReset(Guid userId, string key)
    {
        if (_pendingResets.TryGetValue(userId, out var pending) && pending.Key == key)
        {
            _pendingResets.TryRemove(KeyValuePair.Create(userId, pending));
        }
    }

    /// <summary>
    /// <c>/topics_reset</c>, once confirmed: deletes in Telegram every topic stored for the user in this chat (one
    /// already gone counts as done; flood control is waited out, at most <see cref="MaxRetryAfter"/> per wait and
    /// <see cref="DeleteAttempts"/> attempts per topic), then forgets all of the user's topics, failed ones included
    /// (their rows would only point at topics the bot no longer uses). With <paramref name="recreateAssistant"/> the
    /// assistant's topic is created again; project topics come back lazily, on first use. Safe to run again.
    /// </summary>
    public async Task<TopicsResetResult> ResetAsync(Guid userId, long chatId, bool recreateAssistant, CancellationToken ct)
    {
        int deleted = 0, alreadyGone = 0, failed = 0;
        var gate = _locks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            foreach (var topic in await ListAsync(userId, chatId, ct))
            {
                switch (await DeleteTopicAsync(chatId, topic.ThreadId, ct))
                {
                    case true:
                        deleted++;
                        break;
                    case false:
                        alreadyGone++;
                        break;
                    default:
                        failed++;
                        break;
                }
            }

            await using (var scope = scopes.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<IDeleteTelegramTopicsHandler>()
                    .ExecuteAsync(ct, new DeleteTelegramTopicsRequest(userId));
            }

            foreach (var failure in _failedAt.Keys.Where(k => k.UserId == userId))
            {
                _failedAt.TryRemove(failure, out _);
            }
        }
        finally
        {
            gate.Release();
        }

        var assistant = recreateAssistant ? (await EnsureAssistantAsync(userId, chatId, eager: false, ct)).Topic : null;
        return new TopicsResetResult(deleted, alreadyGone, failed, assistant);
    }

    /// <summary>True when deleted, false when it was already gone, null when Telegram kept refusing.</summary>
    private async Task<bool?> DeleteTopicAsync(long chatId, int threadId, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await telegram.DeleteTopicAsync(chatId, threadId, ct);
            }
            catch (TelegramRateLimitedException ex) when (attempt < DeleteAttempts)
            {
                var wait = ex.RetryAfter < TimeSpan.Zero ? TimeSpan.Zero : ex.RetryAfter > MaxRetryAfter ? MaxRetryAfter : ex.RetryAfter;
                logger.LogInformation("Deleting a topic of chat {ChatId} hit flood control; retrying in {Wait}.", chatId, wait);
                await Task.Delay(wait, time, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Deleting a topic of chat {ChatId} failed; it is forgotten anyway.", chatId);
                return null;
            }
        }
    }

    /// <summary>Drops a stored topic, only while it still points at the same thread (another event may have recreated it).</summary>
    private async Task ForgetAsync(Guid userId, TelegramTopicItem topic, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IDeleteTelegramTopicsHandler>()
            .ExecuteAsync(ct, new DeleteTelegramTopicsRequest(userId, topic.Key, topic.ThreadId));
    }

    /// <summary>Sends into the user's assistant topic.</summary>
    public Task<int> SendToAssistantAsync(Guid userId, long chatId, string text, TelegramKeyboard? keyboard, CancellationToken ct) =>
        SendAsync(userId, chatId, WorkspaceProjects.AssistantKey, AssistantTitle, text, keyboard, ct);

    /// <summary>
    /// The user this chat is linked to, or null: senders that only know the chat (assistant replies, notices) use it to
    /// find the assistant's topic.
    /// </summary>
    public async Task<Guid?> LinkedUserAsync(long chatId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IResolveTelegramChatHandler>()
            .ExecuteAsync(ct, new ResolveTelegramChatRequest(chatId))).UserId;
    }

    /// <summary>The user's assistant topic, created when there is none; null when it cannot be (send to the chat itself).</summary>
    public Task<TelegramTopicItem?> EnsureAssistantTopicAsync(Guid userId, long chatId, CancellationToken ct) =>
        EnsureAsync(userId, chatId, WorkspaceProjects.AssistantKey, AssistantTitle, ct);

    /// <summary>
    /// The assistant topic Telegram reported gone is forgotten and created again (once); null when it cannot be, and the
    /// caller sends to the chat itself.
    /// </summary>
    public async Task<TelegramTopicItem?> ReplaceAssistantTopicAsync(Guid userId, long chatId, TelegramTopicItem gone, CancellationToken ct)
    {
        logger.LogInformation("The assistant topic of chat {ChatId} is gone; forgetting it and creating it again.", chatId);
        await ForgetAsync(userId, gone, ct);
        return (await CreateAsync(userId, chatId, WorkspaceProjects.AssistantKey, AssistantTitle, gone, ct)).Topic;
    }

    /// <summary>A link that opens the topic (<c>https://t.me/&lt;bot&gt;/&lt;thread&gt;</c>), or null when the bot name is unknown.</summary>
    public async Task<string?> LinkAsync(int threadId, CancellationToken ct) =>
        await botInfo.GetUsernameAsync(ct) is { Length: > 0 } username
            ? $"https://t.me/{username}/{threadId.ToString(CultureInfo.InvariantCulture)}"
            : null;

    public static string TopicName(string key, string title) =>
        key == WorkspaceProjects.AssistantKey ? AssistantTitle : ProjectIcon + title;

    private async Task<int> SendChunksAsync(long chatId, int? threadId, string text, TelegramKeyboard? keyboard, CancellationToken ct)
    {
        var chunks = TelegramText.Split(text);
        var last = 0;
        for (var i = 0; i < chunks.Count; i++)
        {
            last = await telegram.SendMessageAsync(chatId, threadId, chunks[i], i == chunks.Count - 1 ? keyboard : null, ct);
        }

        return last;
    }

    /// <summary>Creates the topic of this key unless another event already did while this one waited for the lock.</summary>
    private async Task<TopicCreation> CreateAsync(Guid userId, long chatId, string key, string title, TelegramTopicItem? replacing, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Another event may have created (or recreated) it while this one waited.
            var current = await FindAsync(userId, chatId, key, ct);
            if (current is not null && current.ThreadId != replacing?.ThreadId)
            {
                return new TopicCreation(current, Attempted: false);
            }

            int threadId;
            try
            {
                threadId = await telegram.CreateTopicAsync(chatId, TopicName(key, title), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Creating a topic in chat {ChatId} failed; sending to the chat itself.", chatId);
                _failedAt[(userId, key)] = time.GetUtcNow();
                return new TopicCreation(null, Attempted: true);
            }

            _failedAt.TryRemove((userId, key), out _);

            var created = new TelegramTopicItem(key, threadId, title, replacing?.Machine ?? current?.Machine, replacing?.TabId ?? current?.TabId);
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISaveTelegramTopicHandler>().ExecuteAsync(ct,
                new SaveTelegramTopicRequest(userId, chatId, key, threadId, title, created.Machine, created.TabId));
            return new TopicCreation(created, Attempted: true);
        }
        finally
        {
            gate.Release();
        }
    }
}

/// <summary>
/// What <c>/topics_reset</c> did: topics deleted in Telegram, ones that were already gone, ones Telegram refused to
/// delete (forgotten anyway), and the assistant's new topic (null when it was not, or could not be, created).
/// </summary>
public sealed record TopicsResetResult(int Deleted, int AlreadyGone, int Failed, TelegramTopicItem? Assistant);

/// <summary>
/// The outcome of ensuring a topic: the topic (null when there is none) and whether this call asked Telegram to
/// create one. <see cref="Created"/> is true only when this call created it, not when another event did.
/// </summary>
public sealed record TopicCreation(TelegramTopicItem? Topic, bool Attempted)
{
    public bool Created => Attempted && Topic is not null;
}
