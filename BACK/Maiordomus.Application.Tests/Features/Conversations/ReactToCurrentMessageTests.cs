using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReactToCurrentMessage;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Conversations;

public class ReactToCurrentMessageTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly RecordingChannel _channel = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<ReactToCurrentMessageResponse> React(Guid user, string emoji) =>
        new ReactToCurrentMessageHandler(_db.New(), _clock, [_channel])
            .ExecuteAsync(Ct, new ReactToCurrentMessageRequest(user, emoji));

    private async Task<Guid> Conversation(Guid user, string chat)
    {
        var id = Guid.NewGuid();
        await _db.AddAsync(new Conversation
        {
            Id = id, UserId = user, Channel = ConversationChannels.Telegram, ExternalChatId = chat,
            CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow()
        });
        return id;
    }

    private async Task Inbound(Guid user, Guid conversation, string channelMessageId, ConversationMessageStatus status,
        DateTimeOffset? deliveredAt = null, DateTimeOffset? answeredAt = null)
    {
        await _db.AddAsync(new ConversationMessage
        {
            Id = Guid.NewGuid(), ConversationId = conversation, UserId = user,
            Direction = ConversationMessageDirection.Inbound, ChannelMessageId = channelMessageId, Text = "hi",
            Status = status, CreatedAt = _clock.GetUtcNow(), DeliveredAt = deliveredAt, AnsweredAt = answeredAt
        });
    }

    [Fact]
    public async Task Reacts_on_the_message_in_flight_to_the_agent()
    {
        var conversation = await Conversation(Ana, "100");
        var now = _clock.GetUtcNow();
        await Inbound(Ana, conversation, "100:1", ConversationMessageStatus.Answered, now.AddMinutes(-2), now.AddMinutes(-1));
        await Inbound(Ana, conversation, "100:2", ConversationMessageStatus.Delivered, now);
        await Inbound(Ana, conversation, "100:3", ConversationMessageStatus.Pending);

        var result = await React(Ana, "👍");

        Assert.True(result.Reacted);
        Assert.Equal("👍", result.Emoji);
        Assert.Equal([("100", "100:2", "👍")], _channel.Reactions);
    }

    [Fact]
    public async Task Without_a_message_in_flight_it_reacts_on_the_one_answered_last_within_ten_minutes()
    {
        var conversation = await Conversation(Ana, "100");
        var now = _clock.GetUtcNow();
        await Inbound(Ana, conversation, "100:1", ConversationMessageStatus.Answered, now.AddMinutes(-9), now.AddMinutes(-8));
        await Inbound(Ana, conversation, "100:2", ConversationMessageStatus.Answered, now.AddMinutes(-4), now.AddMinutes(-3));

        await React(Ana, "🎉");

        Assert.Equal([("100", "100:2", "🎉")], _channel.Reactions);
    }

    [Fact]
    public async Task A_message_answered_more_than_ten_minutes_ago_is_no_message_to_react_to()
    {
        var conversation = await Conversation(Ana, "100");
        var now = _clock.GetUtcNow();
        await Inbound(Ana, conversation, "100:1", ConversationMessageStatus.Answered, now.AddMinutes(-12), now.AddMinutes(-11));
        await Inbound(Ana, conversation, "100:2", ConversationMessageStatus.Failed, now.AddMinutes(-2));

        var error = await Assert.ThrowsAsync<BusinessException>(() => React(Ana, "👍"));

        Assert.Equal(ErrorCodes.ReactionNoMessage, error.Code);
        Assert.Empty(_channel.Reactions);
    }

    [Fact]
    public async Task Without_any_message_it_fails_with_the_no_message_code()
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => React(Ana, "👍"));

        Assert.Equal(ErrorCodes.ReactionNoMessage, error.Code);
    }

    [Theory]
    [InlineData("😀")]
    [InlineData("👍👍")]
    [InlineData("ok")]
    [InlineData("")]
    [InlineData(" ")]
    public async Task An_emoji_outside_the_standard_reaction_set_is_refused(string emoji)
    {
        var conversation = await Conversation(Ana, "100");
        await Inbound(Ana, conversation, "100:1", ConversationMessageStatus.Delivered, _clock.GetUtcNow());

        var error = await Assert.ThrowsAsync<BusinessException>(() => React(Ana, emoji));

        Assert.Equal(ErrorCodes.ReactionEmojiNotAllowed, error.Code);
        Assert.Empty(_channel.Reactions);
    }

    [Theory]
    [InlineData("❤️", "❤")]
    [InlineData("❤️‍🔥", "❤‍🔥")]
    [InlineData(" 🔥 ", "🔥")]
    [InlineData("🤷‍♂️", "🤷‍♂")]
    public async Task Emoji_presentation_variants_are_sent_as_the_standard_reaction(string given, string sent)
    {
        var conversation = await Conversation(Ana, "100");
        await Inbound(Ana, conversation, "100:1", ConversationMessageStatus.Delivered, _clock.GetUtcNow());

        var result = await React(Ana, given);

        Assert.Equal(sent, result.Emoji);
        Assert.Equal([("100", "100:1", sent)], _channel.Reactions);
    }

    [Fact]
    public async Task A_user_can_never_react_on_another_users_message()
    {
        var anaConversation = await Conversation(Ana, "100");
        await Inbound(Ana, anaConversation, "100:1", ConversationMessageStatus.Delivered, _clock.GetUtcNow());

        var error = await Assert.ThrowsAsync<BusinessException>(() => React(Bob, "👍"));

        Assert.Equal(ErrorCodes.ReactionNoMessage, error.Code);
        Assert.Empty(_channel.Reactions);
    }

    [Fact]
    public async Task Each_user_reacts_on_their_own_current_message()
    {
        var anaConversation = await Conversation(Ana, "100");
        var bobConversation = await Conversation(Bob, "200");
        await Inbound(Ana, anaConversation, "100:1", ConversationMessageStatus.Delivered, _clock.GetUtcNow());
        await Inbound(Bob, bobConversation, "200:7", ConversationMessageStatus.Delivered, _clock.GetUtcNow());

        await React(Bob, "👀");

        Assert.Equal([("200", "200:7", "👀")], _channel.Reactions);
    }

    [Fact]
    public async Task A_channel_that_could_not_set_the_reaction_is_reported_not_reacted()
    {
        var conversation = await Conversation(Ana, "100");
        await Inbound(Ana, conversation, "100:1", ConversationMessageStatus.Delivered, _clock.GetUtcNow());
        _channel.Succeeds = false;

        var result = await React(Ana, "👍");

        Assert.False(result.Reacted);
    }

    [Fact]
    public async Task Without_a_channel_adapter_for_the_conversation_nothing_is_reacted()
    {
        var conversation = await Conversation(Ana, "100");
        await Inbound(Ana, conversation, "100:1", ConversationMessageStatus.Delivered, _clock.GetUtcNow());

        var result = await new ReactToCurrentMessageHandler(_db.New(), _clock, [])
            .ExecuteAsync(Ct, new ReactToCurrentMessageRequest(Ana, "👍"));

        Assert.False(result.Reacted);
    }

    [Fact]
    public void The_allowed_set_matches_the_Bot_API_standard_reactions()
    {
        Assert.Equal(73, ReactionEmojis.Allowed.Count);
        Assert.Contains("❤", ReactionEmojis.Allowed);
        Assert.Contains("👨‍💻", ReactionEmojis.Allowed);
        Assert.DoesNotContain("❤️", ReactionEmojis.Allowed);
    }

    public sealed class RecordingChannel : IChatChannel
    {
        public string Name => ConversationChannels.Telegram;
        public bool Succeeds { get; set; } = true;
        public List<(string ChatId, string MessageId, string Emoji)> Reactions { get; } = [];

        public Task<bool> SendAsync(string externalChatId, string text, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> ReactAsync(string externalChatId, string channelMessageId, string emoji, CancellationToken ct)
        {
            Reactions.Add((externalChatId, channelMessageId, emoji));
            return Task.FromResult(Succeeds);
        }

        public Task ShowWorkingAsync(Guid userId, Guid promptId, string externalChatId, bool canStop, CancellationToken ct) => Task.CompletedTask;

        public Task ShowProgressAsync(string externalChatId, Guid promptId, string label, CancellationToken ct) => Task.CompletedTask;

        public Task StopWorkingAsync(string externalChatId, Guid promptId, CancellationToken ct) => Task.CompletedTask;
    }
}
