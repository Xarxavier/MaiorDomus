using System.Globalization;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Telegram.GetTelegramTopics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// Delivers agent replies and server notices to Telegram chats, split to the message size limit.
/// <para>
/// Never twice: a message part is sent again only when the failure proves Telegram never got it (the name did not resolve,
/// the connection could not be made; <see cref="TelegramFailures.NeverReachedTelegram"/>) or Telegram asked to wait (429),
/// at most <see cref="DeliveryAttempts"/> times, after <see cref="RetryBackoff"/> (doubled each time) or
/// <c>retry_after</c>. A reset, a timeout or a 5xx may come after Telegram took the message, so it is never repeated and
/// the delivery is <see cref="ChatDelivery.Failed"/>. Every part is bounded by <see cref="DeliveryDeadline"/>, its waits
/// included; a request still running then is aborted and counts as failed (it may have arrived). A text whose first part
/// could not be sent is <see cref="ChatDelivery.NotSent"/> (the caller may send it all again later); once a part arrived, a
/// later failure is <see cref="ChatDelivery.Failed"/>, since sending the text again would repeat what arrived.
/// </para>
/// The caller's cancellation never throws: before a request it is <see cref="ChatDelivery.NotSent"/>, during one
/// <see cref="ChatDelivery.Failed"/>. Failures before any request (finding the topic, the database) are
/// <see cref="ChatDelivery.NotSent"/>.
/// Flood control is shared by the whole bot (<see cref="TelegramHealth"/>): while it holds, a part waits for it when it ends
/// within the deadline, else is not sent.
/// </summary>
/// <remarks>In topic mode the assistant's replies and notices go to the user's assistant topic.</remarks>
public sealed class TelegramChatChannel(
    ITelegramApi telegram,
    ILogger<TelegramChatChannel> logger,
    TelegramTopics? topics = null,
    TelegramWorkingIndicator? working = null,
    TimeProvider? time = null,
    TelegramHealth? health = null) : IChatChannel
{
    /// <summary>Sends per message part, the first included.</summary>
    public const int DeliveryAttempts = 3;

    /// <summary>The wait before the second attempt after a connection failure; doubled before each later one.</summary>
    public static readonly TimeSpan RetryBackoff = TimeSpan.FromSeconds(1);

    /// <summary>How long one message part may take, retries and waits included, so no caller is held for long.</summary>
    public static readonly TimeSpan DeliveryDeadline = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TelegramHealth _health = health ?? new TelegramHealth(time ?? TimeProvider.System, NullLogger<TelegramHealth>.Instance);

    public string Name => ConversationChannels.Telegram;

    public async Task<bool> SendAsync(string externalChatId, string text, CancellationToken ct) =>
        await DeliverAsync(externalChatId, text, ct) == ChatDelivery.Delivered;

    public async Task<ChatDelivery> DeliverAsync(string externalChatId, string text, CancellationToken ct)
    {
        if (!TryParseChatId(externalChatId, out var chatId))
        {
            logger.LogWarning("Refused to send to a malformed Telegram chat id.");
            return ChatDelivery.Failed;
        }

        var parts = TelegramText.Split(text);
        for (var i = 0; i < parts.Count; i++)
        {
            var outcome = await DeliverPartAsync(chatId, parts[i], ct);
            if (outcome == ChatDelivery.Delivered)
            {
                continue;
            }

            if (i > 0)
            {
                logger.LogWarning("Only {Sent} of {Parts} parts of a message reached Telegram chat {ChatId}; the rest is dropped.", i, parts.Count, chatId);
                return ChatDelivery.Failed;
            }

            return outcome;
        }

        return ChatDelivery.Delivered;
    }

    private async Task<ChatDelivery> DeliverPartAsync(long chatId, string part, CancellationToken ct)
    {
        var endsAt = _time.GetUtcNow() + DeliveryDeadline;
        using var deadline = new CancellationTokenSource(DeliveryDeadline, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        // Before any request: whatever fails here (the topic lookup, the database, the deadline) sent nothing.
        Target target;
        try
        {
            target = await TargetAsync(chatId, linked.Token);
        }
        catch (Exception ex)
        {
            logger.LogDebug("Finding where to send in Telegram chat {ChatId} failed ({Error}); nothing was sent.", chatId, ex.Message);
            return ChatDelivery.NotSent;
        }

        // True from the moment a request may be written until a failure proves it never reached Telegram.
        var mayHaveArrived = false;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                if (!await WaitAsync(_health.Remaining, endsAt, linked.Token, ct))
                {
                    logger.LogDebug("Telegram flood control outlasts the delivery deadline; a message to chat {ChatId} was not sent.", chatId);
                    return ChatDelivery.NotSent;
                }

                if (linked.Token.IsCancellationRequested)
                {
                    // The caller or the deadline gave up before this request: nothing went out.
                    return ChatDelivery.NotSent;
                }

                try
                {
                    mayHaveArrived = true;
                    await SendToAsync(chatId, target, part, linked.Token);
                    _health.Reachable();
                    return ChatDelivery.Delivered;
                }
                catch (TelegramTopicGoneException) when (target is { UserId: { } user, Topic: { } gone } && !ct.IsCancellationRequested)
                {
                    // Telegram refused it: the user deleted the topic. Made again (before the next request), then sent again.
                    mayHaveArrived = false;
                    try
                    {
                        target = target with { Topic = await topics!.ReplaceAssistantTopicAsync(user, chatId, gone, linked.Token) };
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogDebug("Making the assistant topic of Telegram chat {ChatId} again failed ({Error}); nothing was sent.", chatId, ex.Message);
                        return ChatDelivery.NotSent;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    TimeSpan wait;
                    if (TelegramFailures.RetryAfterOf(ex) is { } retryAfter)
                    {
                        mayHaveArrived = false;
                        _health.Reachable();
                        _health.Block(retryAfter);
                        wait = retryAfter;
                    }
                    else if (TelegramFailures.NeverReachedTelegram(ex))
                    {
                        mayHaveArrived = false;
                        _health.Unreachable(ex);
                        wait = RetryBackoff * Math.Pow(2, attempt - 1);
                    }
                    else
                    {
                        // Refused, or it may have arrived (a timeout, the deadline cutting the request, a reset, a 5xx).
                        if (TelegramFailures.IsRefusal(ex))
                        {
                            _health.Reachable();
                        }
                        else if (TelegramFailures.IsTimeout(ex, ct) || TelegramFailures.IsTransient(ex, ct))
                        {
                            _health.Unreachable(ex);
                        }

                        // The exception carries no message text: the Bot API error describes the request, not its body.
                        logger.LogWarning(ex, "Sending to Telegram chat {ChatId} failed; not sent again, it may have arrived.", chatId);
                        return ChatDelivery.Failed;
                    }

                    if (attempt >= DeliveryAttempts || !await WaitAsync(wait, endsAt, linked.Token, ct))
                    {
                        // An outage is logged once by TelegramHealth; the caller decides what to do with the text.
                        logger.LogDebug("Sending to Telegram chat {ChatId} did not get through after {Attempts} attempt(s) ({Error}).", chatId, attempt, ex.Message);
                        return ChatDelivery.NotSent;
                    }

                    logger.LogDebug("Sending to Telegram chat {ChatId} did not get through (attempt {Attempt}); retrying in {Wait}.", chatId, attempt, wait);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller gave up: before a request (or after one provably refused) nothing arrived; during one it may have.
            return mayHaveArrived ? ChatDelivery.Failed : ChatDelivery.NotSent;
        }
    }

    /// <summary>
    /// Waits <paramref name="wait"/> when it ends before <paramref name="endsAt"/>; false when it would not (nothing
    /// waited) or the deadline cut it. Only the caller's own cancellation (<paramref name="ct"/>) throws.
    /// </summary>
    private async Task<bool> WaitAsync(TimeSpan wait, DateTimeOffset endsAt, CancellationToken bounded, CancellationToken ct)
    {
        if (wait <= TimeSpan.Zero)
        {
            return true;
        }

        if (_time.GetUtcNow() + wait >= endsAt)
        {
            return false;
        }

        try
        {
            await Task.Delay(wait, _time, bounded);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Where a part goes: in topic mode, for a chat linked to a user, the assistant's topic (or the chat itself when it
    /// cannot be made); otherwise the chat. Only lookups, no message is sent here.
    /// </summary>
    private async Task<Target> TargetAsync(long chatId, CancellationToken ct)
    {
        if (topics is null || !await topics.EnabledAsync(ct) || await topics.LinkedUserAsync(chatId, ct) is not { } user)
        {
            return new Target(null, null);
        }

        return new Target(user, await topics.EnsureAssistantTopicAsync(user, chatId, ct));
    }

    /// <summary>Exactly one request: the part into the target.</summary>
    private Task SendToAsync(long chatId, Target target, string part, CancellationToken ct) =>
        target.UserId is null
            ? telegram.SendMessageAsync(chatId, part, ct)
            : telegram.SendMessageAsync(chatId, target.Topic?.ThreadId, part, null, ct);

    /// <param name="UserId">Set in topic mode for a linked chat: the part goes through the topic-aware send.</param>
    private sealed record Target(Guid? UserId, TelegramTopicItem? Topic);

    /// <summary>
    /// Inbound messages are stored as <c>&lt;chatId&gt;:&lt;messageId&gt;</c> (Telegram message ids are unique
    /// per chat only). The chat part must be <paramref name="externalChatId"/>, so a reaction never lands in
    /// another chat than the conversation's.
    /// </summary>
    public async Task<bool> ReactAsync(string externalChatId, string channelMessageId, string emoji, CancellationToken ct)
    {
        var prefix = externalChatId + ":";
        if (!TryParseChatId(externalChatId, out var chatId)
            || !channelMessageId.StartsWith(prefix, StringComparison.Ordinal)
            || !int.TryParse(channelMessageId.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var messageId))
        {
            logger.LogWarning("Refused to react on a malformed Telegram message id.");
            return false;
        }

        try
        {
            await telegram.SetReactionAsync(chatId, messageId, emoji, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Reacting on Telegram message {MessageId} in chat {ChatId} failed.", messageId, chatId);
            return false;
        }
    }

    public Task ShowWorkingAsync(Guid userId, Guid promptId, string externalChatId, bool canStop, CancellationToken ct)
    {
        if (working is not null && TryParseChatId(externalChatId, out var chatId))
        {
            working.Start(userId, chatId, promptId, canStop);
        }

        return Task.CompletedTask;
    }

    public async Task ShowProgressAsync(string externalChatId, Guid promptId, string label, CancellationToken ct)
    {
        if (working is not null && TryParseChatId(externalChatId, out var chatId))
        {
            await working.ShowProgressAsync(chatId, promptId, label);
        }
    }

    public async Task StopWorkingAsync(string externalChatId, Guid promptId, CancellationToken ct)
    {
        if (working is not null && TryParseChatId(externalChatId, out var chatId))
        {
            await working.StopAsync(chatId, promptId);
        }
    }

    private static bool TryParseChatId(string externalChatId, out long chatId) =>
        long.TryParse(externalChatId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out chatId);
}
