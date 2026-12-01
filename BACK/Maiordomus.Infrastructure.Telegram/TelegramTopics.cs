using System.Collections.Concurrent;
using System.Globalization;
using Maiordomus.Application.Common.Workspace;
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

    public const string AssistantTitle = "🏠 Asistente";
    public const string ProjectIcon = "📁 ";

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<(Guid UserId, string Key), DateTimeOffset> _failedAt = new();

    public Task<bool> EnabledAsync(CancellationToken ct) => telegram.TopicsEnabledAsync(ct);

    public async Task<IReadOnlyList<TelegramTopicItem>> ListAsync(Guid userId, long chatId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IGetTelegramTopicsHandler>()
            .ExecuteAsync(ct, new GetTelegramTopicsRequest(userId, chatId))).Topics;
    }

    public async Task<TelegramTopicItem?> FindByThreadAsync(Guid userId, long chatId, int threadId, CancellationToken ct) =>
        (await ListAsync(userId, chatId, ct)).FirstOrDefault(t => t.ThreadId == threadId);

    public async Task<TelegramTopicItem?> FindAsync(Guid userId, long chatId, string key, CancellationToken ct) =>
        (await ListAsync(userId, chatId, ct)).FirstOrDefault(t => t.Key == key);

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
    /// Sends text (split to the message limit) into the topic of this key, creating it when needed and once
    /// more when the user deleted it; the last chunk carries the buttons. Without a topic the text goes to the
    /// chat itself, so nothing is lost. Returns the id of the last message.
    /// </summary>
    public async Task<int> SendAsync(Guid userId, long chatId, string key, string title, string text, TelegramKeyboard? keyboard, CancellationToken ct)
    {
        var topic = await EnsureAsync(userId, chatId, key, title, ct);
        try
        {
            return await SendChunksAsync(chatId, topic?.ThreadId, text, keyboard, ct);
        }
        catch (TelegramTopicGoneException) when (topic is not null)
        {
            var again = (await CreateAsync(userId, chatId, key, title, topic, ct)).Topic;
            return await SendChunksAsync(chatId, again?.ThreadId, text, keyboard, ct);
        }
    }

    /// <summary>Sends into the user's assistant topic.</summary>
    public Task<int> SendToAssistantAsync(Guid userId, long chatId, string text, TelegramKeyboard? keyboard, CancellationToken ct) =>
        SendAsync(userId, chatId, WorkspaceProjects.AssistantKey, AssistantTitle, text, keyboard, ct);

    /// <summary>
    /// Sends into the assistant topic of the user this chat is linked to: for senders that only know the chat
    /// (assistant replies, notices). False when the chat is linked to nobody, so the caller sends as before.
    /// </summary>
    public async Task<bool> TrySendToAssistantAsync(long chatId, string text, CancellationToken ct)
    {
        Guid? userId;
        await using (var scope = scopes.CreateAsyncScope())
        {
            userId = (await scope.ServiceProvider.GetRequiredService<IResolveTelegramChatHandler>()
                .ExecuteAsync(ct, new ResolveTelegramChatRequest(chatId))).UserId;
        }

        if (userId is not { } user)
        {
            return false;
        }

        await SendToAssistantAsync(user, chatId, text, null, ct);
        return true;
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
/// The outcome of ensuring a topic: the topic (null when there is none) and whether this call asked Telegram to
/// create one. <see cref="Created"/> is true only when this call created it, not when another event did.
/// </summary>
public sealed record TopicCreation(TelegramTopicItem? Topic, bool Attempted)
{
    public bool Created => Attempted && Topic is not null;
}
