using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations.IsPromptInFlight;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Conversations;

public class IsPromptInFlightHandlerTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> SeedAsync(Guid user, ConversationMessageStatus status, ConversationMessageDirection direction = ConversationMessageDirection.Inbound)
    {
        var message = new ConversationMessage
        {
            Id = Guid.NewGuid(), ConversationId = Guid.NewGuid(), UserId = user, Direction = direction, Text = "hi",
            Status = status, CreatedAt = TestClock.DefaultStart,
        };
        await _db.AddAsync(message);
        return message.Id;
    }

    private async Task<bool> InFlightAsync(Guid user, Guid prompt) =>
        (await new IsPromptInFlightHandler(_db.New()).ExecuteAsync(Ct, new IsPromptInFlightRequest(user, prompt))).InFlight;

    [Fact]
    public async Task A_delivered_prompt_is_in_flight()
    {
        var prompt = await SeedAsync(Ana, ConversationMessageStatus.Delivered);

        Assert.True(await InFlightAsync(Ana, prompt));
    }

    [Theory]
    [InlineData(ConversationMessageStatus.Pending)]
    [InlineData(ConversationMessageStatus.Answered)]
    [InlineData(ConversationMessageStatus.Failed)]
    public async Task A_prompt_not_with_the_agent_is_not_in_flight(ConversationMessageStatus status)
    {
        var prompt = await SeedAsync(Ana, status);

        Assert.False(await InFlightAsync(Ana, prompt));
    }

    [Fact]
    public async Task Another_users_prompt_is_never_reported()
    {
        var prompt = await SeedAsync(Bob, ConversationMessageStatus.Delivered);

        Assert.False(await InFlightAsync(Ana, prompt));
    }

    [Fact]
    public async Task An_unknown_or_outbound_message_is_not_in_flight()
    {
        var outbound = await SeedAsync(Ana, ConversationMessageStatus.Delivered, ConversationMessageDirection.Outbound);

        Assert.False(await InFlightAsync(Ana, outbound));
        Assert.False(await InFlightAsync(Ana, Guid.NewGuid()));
    }
}
