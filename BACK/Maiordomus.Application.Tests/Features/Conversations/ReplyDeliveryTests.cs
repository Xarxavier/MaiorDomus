using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.GetUndeliveredReplies;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.RecordAgentReply;
using Maiordomus.Application.Features.Conversations.RecordReplyDelivery;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Conversations;

/// <summary>
/// A reply the chat could not take is kept as undelivered (outbound <c>pending</c>) and handed out again, oldest first per
/// user, until it gets through or is too old; later replies of that user wait behind it so the order holds.
/// </summary>
public class ReplyDeliveryTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Queues a prompt, sends it and records the agent's reply.</summary>
    private async Task<RecordAgentReplyResponse> ReplyAsync(Guid user, string text)
    {
        var received = await new ReceiveInboundMessageHandler(_db.New(), _clock).ExecuteAsync(Ct,
            new ReceiveInboundMessageRequest(user, ConversationChannels.Telegram, user == Ana ? "100" : "200", $"m:{Guid.NewGuid()}", "q"));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await new GetNextPendingPromptHandler(_db.New(), _clock).ExecuteAsync(Ct, new GetNextPendingPromptRequest(user, false));
        var reply = await new RecordAgentReplyHandler(_db.New(), _clock).ExecuteAsync(Ct, new RecordAgentReplyRequest(user, received.MessageId, text, "s"));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return reply!;
    }

    private Task<bool> RecordAsync(Guid user, Guid reply, ReplyDeliveryResult result) =>
        new RecordReplyDeliveryHandler(_db.New(), _clock).ExecuteAsync(Ct, new RecordReplyDeliveryRequest(user, reply, result))
            .ContinueWith(t => t.Result.Changed, TaskScheduler.Default);

    private Task<GetUndeliveredRepliesResponse> UndeliveredAsync(Guid? user = null) =>
        new GetUndeliveredRepliesHandler(_db.New(), _clock).ExecuteAsync(Ct, new GetUndeliveredRepliesRequest(user));

    /// <summary>A reply recorded and handed over successfully, as the hub does on the direct path.</summary>
    private async Task<RecordAgentReplyResponse> DeliveredReplyAsync(Guid user, string text)
    {
        var reply = await ReplyAsync(user, text);
        await RecordAsync(user, reply.ReplyId, ReplyDeliveryResult.Delivered);
        return reply;
    }

    private async Task<ConversationMessage> RowAsync(Guid id) => (await _db.AllAsync<ConversationMessage>()).Single(m => m.Id == id);

    [Fact]
    public async Task A_reply_is_stored_undelivered_until_its_hand_over_is_recorded()
    {
        var reply = await ReplyAsync(Ana, "hello");

        // Pending before the send: should the server stop mid-way, the heartbeat still hands it out, and a later reply
        // can never overtake it.
        Assert.False(reply.Queued);
        Assert.Equal(ConversationMessageStatus.Pending, (await RowAsync(reply.ReplyId)).Status);

        Assert.True(await RecordAsync(Ana, reply.ReplyId, ReplyDeliveryResult.Delivered));
        Assert.Equal(ConversationMessageStatus.Delivered, (await RowAsync(reply.ReplyId)).Status);
        Assert.Empty((await UndeliveredAsync()).Next);
    }

    [Fact]
    public async Task A_reply_recorded_while_an_earlier_one_is_still_being_handed_over_is_queued_behind_it()
    {
        var first = await ReplyAsync(Ana, "one");

        var second = await ReplyAsync(Ana, "two");

        Assert.False(first.Queued);
        Assert.True(second.Queued);
        Assert.Equal(first.ReplyId, Assert.Single((await UndeliveredAsync()).Next).ReplyId);
    }

    [Fact]
    public async Task The_lookup_can_be_narrowed_to_one_user_and_reports_count_and_oldest()
    {
        var anas = await ReplyAsync(Ana, "one");
        await ReplyAsync(Ana, "two");
        var bobs = await ReplyAsync(Bob, "bob");

        var all = await UndeliveredAsync();
        var bob = await UndeliveredAsync(Bob);

        Assert.Equal(3, all.Count);
        Assert.Equal((await RowAsync(anas.ReplyId)).CreatedAt, all.OldestCreatedAt);
        Assert.Equal(bobs.ReplyId, Assert.Single(bob.Next).ReplyId);
        Assert.Equal(1, bob.Count);
    }

    [Fact]
    public async Task A_reply_that_did_not_get_through_is_kept_and_handed_out_again()
    {
        var reply = await ReplyAsync(Ana, "hello");

        Assert.True(await RecordAsync(Ana, reply.ReplyId, ReplyDeliveryResult.NotSent));

        var next = Assert.Single((await UndeliveredAsync()).Next);
        Assert.Equal((Ana, reply.ReplyId, "telegram", "100", "hello"), (next.UserId, next.ReplyId, next.Channel, next.ExternalChatId, next.Text));
        Assert.Equal(ConversationMessageStatus.Pending, (await RowAsync(reply.ReplyId)).Status);
    }

    [Fact]
    public async Task Later_replies_wait_behind_an_undelivered_one_and_go_out_in_order_one_per_user()
    {
        var first = await ReplyAsync(Ana, "one");
        await RecordAsync(Ana, first.ReplyId, ReplyDeliveryResult.NotSent);
        var second = await ReplyAsync(Ana, "two");
        var bobs = await ReplyAsync(Bob, "bob");
        await RecordAsync(Bob, bobs.ReplyId, ReplyDeliveryResult.NotSent);

        Assert.True(second.Queued);
        Assert.Equal([(Bob, "bob"), (Ana, "one")], (await UndeliveredAsync()).Next.Select(n => (n.UserId, n.Text)).OrderBy(n => n.Text));

        Assert.True(await RecordAsync(Ana, first.ReplyId, ReplyDeliveryResult.Delivered));
        Assert.Equal("two", (await UndeliveredAsync()).Next.Single(n => n.UserId == Ana).Text);
        var delivered = await RowAsync(first.ReplyId);
        Assert.Equal(ConversationMessageStatus.Delivered, delivered.Status);
        Assert.Equal(_clock.GetUtcNow(), delivered.DeliveredAt);
    }

    [Fact]
    public async Task A_reply_older_than_the_cap_is_given_up_and_reported_once()
    {
        var reply = await ReplyAsync(Ana, "stale");
        await RecordAsync(Ana, reply.ReplyId, ReplyDeliveryResult.NotSent);
        _clock.Advance(GetUndeliveredRepliesHandler.MaxAge);

        var result = await UndeliveredAsync();

        Assert.Empty(result.Next);
        var expired = Assert.Single(result.Expired);
        Assert.Equal((Ana, reply.ReplyId, "100"), (expired.UserId, expired.ReplyId, expired.ExternalChatId));
        Assert.Equal(ConversationMessageStatus.Failed, (await RowAsync(reply.ReplyId)).Status);
        Assert.Empty((await UndeliveredAsync()).Expired);
    }

    [Fact]
    public async Task A_reply_just_under_the_cap_is_still_handed_out()
    {
        var reply = await ReplyAsync(Ana, "late");
        await RecordAsync(Ana, reply.ReplyId, ReplyDeliveryResult.NotSent);
        _clock.Advance(GetUndeliveredRepliesHandler.MaxAge - TimeSpan.FromMilliseconds(2));

        Assert.Single((await UndeliveredAsync()).Next);
    }

    [Fact]
    public async Task A_failed_delivery_is_given_up()
    {
        var reply = await ReplyAsync(Ana, "hello");
        await RecordAsync(Ana, reply.ReplyId, ReplyDeliveryResult.NotSent);

        Assert.True(await RecordAsync(Ana, reply.ReplyId, ReplyDeliveryResult.Failed));

        Assert.Equal(ConversationMessageStatus.Failed, (await RowAsync(reply.ReplyId)).Status);
        Assert.Empty((await UndeliveredAsync()).Next);
    }

    [Fact]
    public async Task Only_the_owner_changes_a_reply_and_a_delivered_one_is_not_given_up()
    {
        var reply = await DeliveredReplyAsync(Ana, "hello");

        Assert.False(await RecordAsync(Bob, reply.ReplyId, ReplyDeliveryResult.NotSent));
        Assert.False(await RecordAsync(Ana, reply.ReplyId, ReplyDeliveryResult.Failed));
        Assert.False(await RecordAsync(Ana, Guid.NewGuid(), ReplyDeliveryResult.NotSent));

        Assert.Equal(ConversationMessageStatus.Delivered, (await RowAsync(reply.ReplyId)).Status);
    }

    [Fact]
    public async Task An_undelivered_reply_is_not_a_prompt()
    {
        await ReplyAsync(Ana, "hello");

        var received = await new ReceiveInboundMessageHandler(_db.New(), _clock).ExecuteAsync(Ct,
            new ReceiveInboundMessageRequest(Ana, ConversationChannels.Telegram, "100", "100:new", "next"));
        var next = await new GetNextPendingPromptHandler(_db.New(), _clock).ExecuteAsync(Ct, new GetNextPendingPromptRequest(Ana, false));

        Assert.Equal(0, received.Ahead);
        Assert.Equal(received.MessageId, next.Prompt?.Id);
    }
}
