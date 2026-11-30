using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.GetLastReply;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Conversations;

public class GetLastReplyHandlerTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly Guid AnaConversation = Guid.NewGuid();

    private readonly TestDb _db = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<GetLastReplyResponse> GetAsync(Guid user) =>
        new GetLastReplyHandler(_db.New()).ExecuteAsync(Ct, new GetLastReplyRequest(user, ConversationChannels.Telegram));

    private static ConversationMessage Reply(Guid conversation, Guid user, string text, int minute, ConversationMessageDirection direction = ConversationMessageDirection.Outbound) =>
        new()
        {
            Id = Guid.NewGuid(), ConversationId = conversation, UserId = user, Direction = direction, Text = text,
            Status = ConversationMessageStatus.Answered, CreatedAt = TestClock.DefaultStart.AddMinutes(minute),
        };

    private Task SeedAsync(DateTimeOffset? resetAt = null)
    {
        var bobConversation = Guid.NewGuid();
        return _db.AddAsync(
            new Conversation
            {
                Id = AnaConversation, UserId = Ana, Channel = ConversationChannels.Telegram, ExternalChatId = "100",
                CreatedAt = TestClock.DefaultStart, UpdatedAt = TestClock.DefaultStart, ResetAt = resetAt,
            },
            new Conversation
            {
                Id = bobConversation, UserId = Bob, Channel = ConversationChannels.Telegram, ExternalChatId = "200",
                CreatedAt = TestClock.DefaultStart, UpdatedAt = TestClock.DefaultStart,
            },
            Reply(AnaConversation, Ana, "first answer", 1),
            Reply(AnaConversation, Ana, "latest answer", 2),
            Reply(AnaConversation, Ana, "a later question", 3, ConversationMessageDirection.Inbound),
            Reply(bobConversation, Bob, "bob's answer", 4));
    }

    [Fact]
    public async Task Returns_the_users_latest_assistant_reply()
    {
        await SeedAsync();

        var last = await GetAsync(Ana);

        Assert.Equal(new GetLastReplyResponse("latest answer", TestClock.DefaultStart.AddMinutes(2)), last);
    }

    [Fact]
    public async Task Nothing_before_the_conversation_started_over_or_without_a_conversation()
    {
        await SeedAsync(resetAt: TestClock.DefaultStart.AddMinutes(5));

        Assert.Equal(new GetLastReplyResponse(null, null), await GetAsync(Ana));
        Assert.Equal(new GetLastReplyResponse(null, null), await GetAsync(Guid.NewGuid()));
    }
}
