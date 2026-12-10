using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.RecordAgentError;
using Maiordomus.Application.Features.Conversations.RecordAgentReply;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Conversations;

public class ConversationHandlersTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private const string Telegram = ConversationChannels.Telegram;

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<ReceiveInboundMessageResponse> Receive(Guid user, string messageId, string text, string chat = "100")
    {
        var result = await new ReceiveInboundMessageHandler(_db.New(), _clock)
            .ExecuteAsync(Ct, new ReceiveInboundMessageRequest(user, Telegram, chat, messageId, text));
        // Queue order is arrival time; a frozen clock would make consecutive messages tie.
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return result;
    }

    private Task<GetNextPendingPromptResponse> Next(Guid user, bool reconnected = false) =>
        new GetNextPendingPromptHandler(_db.New(), _clock).ExecuteAsync(Ct, new GetNextPendingPromptRequest(user, reconnected));

    private Task<RecordAgentReplyResponse?> Reply(Guid user, Guid promptId, string text, string? session) =>
        new RecordAgentReplyHandler(_db.New(), _clock).ExecuteAsync(Ct, new RecordAgentReplyRequest(user, promptId, text, session));

    private Task<RecordAgentErrorResponse?> Error(Guid user, Guid promptId) =>
        new RecordAgentErrorHandler(_db.New(), _clock).ExecuteAsync(Ct, new RecordAgentErrorRequest(user, promptId));

    private Task<ResetConversationResponse> Reset(Guid user) =>
        new ResetConversationHandler(_db.New(), _clock).ExecuteAsync(Ct, new ResetConversationRequest(user, Telegram));

    [Fact]
    public async Task An_inbound_message_creates_the_conversation_and_is_stored_pending()
    {
        var receivedAt = _clock.GetUtcNow();
        var result = await Receive(Ana, "100:1", "hello");

        Assert.False(result.Duplicate);
        var conversation = Assert.Single(await _db.AllAsync<Conversation>());
        Assert.Equal(result.ConversationId, conversation.Id);
        Assert.Equal(Ana, conversation.UserId);
        Assert.Equal(Telegram, conversation.Channel);
        Assert.Equal("100", conversation.ExternalChatId);
        Assert.Null(conversation.ClaudeSessionId);
        Assert.Equal(receivedAt, conversation.CreatedAt);
        var message = Assert.Single(await _db.AllAsync<ConversationMessage>());
        Assert.Equal(result.MessageId, message.Id);
        Assert.Equal(conversation.Id, message.ConversationId);
        Assert.Equal(Ana, message.UserId);
        Assert.Equal(ConversationMessageDirection.Inbound, message.Direction);
        Assert.Equal("100:1", message.ChannelMessageId);
        Assert.Equal("hello", message.Text);
        Assert.Equal(ConversationMessageStatus.Pending, message.Status);
        Assert.Equal(receivedAt, message.CreatedAt);
    }

    [Fact]
    public async Task A_message_with_nothing_waiting_has_nothing_ahead()
    {
        var result = await Receive(Ana, "100:1", "hello");

        Assert.Equal(0, result.Ahead);
    }

    [Fact]
    public async Task Ahead_counts_the_users_prompts_in_flight_or_waiting_before_it()
    {
        await Receive(Ana, "100:1", "one");
        Assert.NotNull((await Next(Ana)).Prompt);
        await Receive(Bob, "100:9", "someone else's");

        var second = await Receive(Ana, "100:2", "two");
        var third = await Receive(Ana, "100:3", "three");

        Assert.Equal(1, second.Ahead);
        Assert.Equal(2, third.Ahead);
    }

    [Fact]
    public async Task A_prompt_in_flight_past_the_timeout_is_not_ahead_but_one_just_inside_is()
    {
        await Receive(Ana, "100:1", "one");
        await Next(Ana);
        _clock.Advance(GetNextPendingPromptHandler.InFlightTimeout - TimeSpan.FromMilliseconds(1));

        // 1 ms before the timeout "one" is still ahead; Receive moves the clock 1 ms, so for "three" it has timed out
        // (it is failed, never answered) and only "two" is ahead.
        var inside = await Receive(Ana, "100:2", "two");
        var atTimeout = await Receive(Ana, "100:3", "three");

        Assert.Equal(1, inside.Ahead);
        Assert.Equal(1, atTimeout.Ahead);
    }

    [Fact]
    public async Task Answered_or_failed_prompts_are_not_ahead()
    {
        var first = await Receive(Ana, "100:1", "one");
        await Next(Ana);
        await Reply(Ana, first.MessageId, "done", "s1");
        var second = await Receive(Ana, "100:2", "two");
        await Next(Ana);
        await Error(Ana, second.MessageId);

        var third = await Receive(Ana, "100:3", "three");

        Assert.Equal(0, third.Ahead);
    }

    [Fact]
    public async Task A_duplicate_reports_nothing_ahead()
    {
        await Receive(Ana, "100:1", "one");
        await Receive(Ana, "100:2", "two");

        var again = await Receive(Ana, "100:2", "two");

        Assert.True(again.Duplicate);
        Assert.Equal(0, again.Ahead);
    }

    [Fact]
    public async Task The_same_channel_message_is_stored_once()
    {
        var first = await Receive(Ana, "100:1", "hello");
        var second = await Receive(Ana, "100:1", "hello");

        Assert.True(second.Duplicate);
        Assert.Equal(first.MessageId, second.MessageId);
        Assert.Single(await _db.AllAsync<ConversationMessage>());
    }

    [Fact]
    public async Task A_user_keeps_one_conversation_per_channel_and_each_user_has_their_own()
    {
        var first = await Receive(Ana, "100:1", "one");
        var second = await Receive(Ana, "100:2", "two");
        var bob = await Receive(Bob, "200:1", "hi", chat: "200");

        Assert.Equal(first.ConversationId, second.ConversationId);
        Assert.NotEqual(first.ConversationId, bob.ConversationId);
        Assert.Equal(2, (await _db.AllAsync<Conversation>()).Count);
    }

    [Fact]
    public async Task Pending_prompts_are_claimed_oldest_first_and_one_at_a_time()
    {
        var first = await Receive(Ana, "100:1", "one");
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Receive(Ana, "100:2", "two");

        var claimed = await Next(Ana);
        var blocked = await Next(Ana);

        Assert.NotNull(claimed.Prompt);
        Assert.Equal(first.MessageId, claimed.Prompt.Id);
        Assert.Equal(first.ConversationId, claimed.Prompt.ConversationId);
        Assert.Equal("one", claimed.Prompt.Text);
        Assert.Null(claimed.Prompt.SessionId);
        Assert.Null(blocked.Prompt);
        var stored = (await _db.AllAsync<ConversationMessage>()).Single(m => m.Id == first.MessageId);
        Assert.Equal(ConversationMessageStatus.Delivered, stored.Status);
        Assert.Equal(_clock.GetUtcNow(), stored.DeliveredAt);
    }

    [Fact]
    public async Task Another_users_queue_is_never_claimed()
    {
        await Receive(Bob, "200:1", "bob's", chat: "200");

        var claimed = await Next(Ana);

        Assert.Null(claimed.Prompt);
    }

    [Fact]
    public async Task A_reply_answers_the_prompt_stores_the_outbound_message_and_the_session()
    {
        var inbound = await Receive(Ana, "100:1", "one");
        await Next(Ana);
        _clock.Advance(TimeSpan.FromSeconds(5));

        var result = await Reply(Ana, inbound.MessageId, "answer", "session-1");

        Assert.NotNull(result);
        Assert.Equal(Telegram, result.Channel);
        Assert.Equal("100", result.ExternalChatId);
        Assert.Equal("answer", result.Text);
        var messages = await _db.AllAsync<ConversationMessage>();
        var prompt = messages.Single(m => m.Id == inbound.MessageId);
        Assert.Equal(ConversationMessageStatus.Answered, prompt.Status);
        Assert.Equal(_clock.GetUtcNow(), prompt.AnsweredAt);
        var outbound = messages.Single(m => m.Direction == ConversationMessageDirection.Outbound);
        Assert.Equal("answer", outbound.Text);
        Assert.Equal(Ana, outbound.UserId);
        Assert.Equal(inbound.ConversationId, outbound.ConversationId);
        // Undelivered until the hub records that the chat took it.
        Assert.Equal(ConversationMessageStatus.Pending, outbound.Status);
        Assert.Null(outbound.ChannelMessageId);
        var session = Assert.Single(await _db.AllAsync<ConversationSession>());
        Assert.Equal(("session-1", "default", inbound.ConversationId), (session.ClaudeSessionId, session.Machine, session.ConversationId));
    }

    [Fact]
    public async Task After_a_reply_the_next_prompt_resumes_the_reported_session()
    {
        var first = await Receive(Ana, "100:1", "one");
        await Receive(Ana, "100:2", "two");
        await Next(Ana);
        await Reply(Ana, first.MessageId, "answer", "session-1");

        var next = await Next(Ana);

        Assert.Equal("two", next.Prompt?.Text);
        Assert.Equal("session-1", next.Prompt?.SessionId);
    }

    [Fact]
    public async Task A_reply_for_another_users_prompt_is_ignored()
    {
        var inbound = await Receive(Bob, "200:1", "bob's", chat: "200");
        await Next(Bob);

        var result = await Reply(Ana, inbound.MessageId, "stolen", "session-x");

        Assert.Null(result);
        Assert.Single(await _db.AllAsync<ConversationMessage>());
        Assert.Equal(ConversationMessageStatus.Delivered, (await _db.AllAsync<ConversationMessage>()).Single().Status);
        Assert.Empty(await _db.AllAsync<ConversationSession>());
    }

    [Fact]
    public async Task A_second_reply_to_an_answered_prompt_is_ignored()
    {
        var inbound = await Receive(Ana, "100:1", "one");
        await Next(Ana);
        await Reply(Ana, inbound.MessageId, "answer", "session-1");

        var again = await Reply(Ana, inbound.MessageId, "answer", "session-1");

        Assert.Null(again);
        Assert.Single(await _db.AllAsync<ConversationMessage>(), m => m.Direction == ConversationMessageDirection.Outbound);
    }

    [Fact]
    public async Task Reset_clears_the_session_and_a_late_reply_does_not_bring_it_back()
    {
        var first = await Receive(Ana, "100:1", "one");
        await Next(Ana);
        await Reply(Ana, first.MessageId, "answer", "session-1");
        var second = await Receive(Ana, "100:2", "two");
        await Next(Ana);
        _clock.Advance(TimeSpan.FromSeconds(1));

        var reset = await Reset(Ana);
        await Reply(Ana, second.MessageId, "late", "session-1");

        Assert.Equal(first.ConversationId, reset.ConversationId);
        var conversation = Assert.Single(await _db.AllAsync<Conversation>());
        Assert.Empty(await _db.AllAsync<ConversationSession>());
        Assert.Equal(_clock.GetUtcNow(), conversation.ResetAt);
    }

    [Fact]
    public async Task Reset_without_a_conversation_reports_none()
    {
        var reset = await Reset(Ana);

        Assert.Null(reset.ConversationId);
    }

    [Fact]
    public async Task An_agent_error_fails_the_prompt_and_frees_the_queue()
    {
        var first = await Receive(Ana, "100:1", "one");
        await Receive(Ana, "100:2", "two");
        await Next(Ana);

        var failed = await Error(Ana, first.MessageId);
        var next = await Next(Ana);

        Assert.Equal("100", failed?.ExternalChatId);
        Assert.Equal(ConversationMessageStatus.Failed, (await _db.AllAsync<ConversationMessage>()).Single(m => m.Id == first.MessageId).Status);
        Assert.Equal("two", next.Prompt?.Text);
    }

    [Fact]
    public async Task An_agent_error_for_another_users_prompt_is_ignored()
    {
        var inbound = await Receive(Bob, "200:1", "bob's", chat: "200");
        await Next(Bob);

        Assert.Null(await Error(Ana, inbound.MessageId));
        Assert.Equal(ConversationMessageStatus.Delivered, (await _db.AllAsync<ConversationMessage>()).Single().Status);
    }

    [Fact]
    public async Task An_in_flight_prompt_fails_after_ten_minutes_and_the_next_one_is_sent()
    {
        var first = await Receive(Ana, "100:1", "one");
        await Receive(Ana, "100:2", "two");
        await Next(Ana);
        _clock.Advance(GetNextPendingPromptHandler.InFlightTimeout - TimeSpan.FromSeconds(1));
        Assert.Null((await Next(Ana)).Prompt);
        _clock.Advance(TimeSpan.FromSeconds(1));

        var next = await Next(Ana);

        var timedOut = Assert.Single(next.TimedOut);
        Assert.Equal(first.MessageId, timedOut.Id);
        Assert.Equal(Telegram, timedOut.Channel);
        Assert.Equal("100", timedOut.ExternalChatId);
        Assert.Equal("two", next.Prompt?.Text);
        Assert.Equal(ConversationMessageStatus.Failed, (await _db.AllAsync<ConversationMessage>()).Single(m => m.Id == first.MessageId).Status);
    }

    [Fact]
    public async Task On_reconnect_the_in_flight_prompt_is_sent_again()
    {
        // The agent drops a prompt whose connection died and expects it again on the next connection.
        var first = await Receive(Ana, "100:1", "one");
        await Next(Ana);

        var again = await Next(Ana, reconnected: true);

        Assert.Equal(first.MessageId, again.Prompt?.Id);
        Assert.Empty(again.TimedOut);
    }
}
