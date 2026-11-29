using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReactToCurrentMessage;
using Maiordomus.Application.Tests.Features.Conversations;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Mcp.Tools;
using ModelContextProtocol;

namespace Maiordomus.Application.Tests.Features.McpTools;

public class MessageToolsTests
{
    private static readonly Guid UserA = Guid.NewGuid();
    private static readonly Guid UserB = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly ReactToCurrentMessageTests.RecordingChannel _channel = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private MessageTools Tools(Guid user) =>
        new(new ReactToCurrentMessageHandler(_db.New(), _clock, [_channel]), ToolUser.For(user));

    private async Task InFlight(Guid user, string chat, string channelMessageId)
    {
        var conversation = Guid.NewGuid();
        await _db.AddAsync(
            new Conversation
            {
                Id = conversation, UserId = user, Channel = ConversationChannels.Telegram, ExternalChatId = chat,
                CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow()
            },
            new ConversationMessage
            {
                Id = Guid.NewGuid(), ConversationId = conversation, UserId = user,
                Direction = ConversationMessageDirection.Inbound, ChannelMessageId = channelMessageId, Text = "hi",
                Status = ConversationMessageStatus.Delivered, CreatedAt = _clock.GetUtcNow(), DeliveredAt = _clock.GetUtcNow()
            });
    }

    [Fact]
    public async Task Message_react_reacts_on_the_request_users_current_message()
    {
        await InFlight(UserA, "100", "100:5");
        await InFlight(UserB, "200", "200:9");

        var result = await Tools(UserA).ReactAsync("❤️", Ct);

        Assert.True(result.Reacted);
        Assert.Equal("❤", result.Emoji);
        Assert.Equal([("100", "100:5", "❤")], _channel.Reactions);
    }

    [Fact]
    public async Task Business_rule_codes_reach_the_model()
    {
        var noMessage = await Assert.ThrowsAsync<McpException>(() => Tools(UserB).ReactAsync("👍", Ct));
        await InFlight(UserA, "100", "100:5");
        var notAllowed = await Assert.ThrowsAsync<McpException>(() => Tools(UserA).ReactAsync("😀", Ct));

        Assert.Equal(ErrorCodes.ReactionNoMessage, noMessage.Message);
        Assert.Equal(ErrorCodes.ReactionEmojiNotAllowed, notAllowed.Message);
        Assert.Empty(_channel.Reactions);
    }
}
