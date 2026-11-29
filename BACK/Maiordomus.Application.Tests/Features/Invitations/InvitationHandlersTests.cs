using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Invitations.CreateInvitation;
using Maiordomus.Application.Features.Invitations.ListInvitations;
using Maiordomus.Application.Tests.Support;
using Microsoft.Extensions.Options;

namespace Maiordomus.Application.Tests.Features.Invitations;

public class InvitationHandlersTests
{
    private static readonly Guid AdminId = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private Task<CreateInvitationResponse> Create(string? email, string? note) =>
        new CreateInvitationHandler(_db.New(), new FixedSecrets(), Options.Create(new AuthOptions()), _clock)
            .ExecuteAsync(TestContext.Current.CancellationToken, new CreateInvitationRequest(AdminId, email, note));

    [Fact]
    public async Task Creates_an_invitation_valid_for_seven_days()
    {
        var result = await Create(" New@example.com ", "  for my sister ");

        Assert.Equal("INVITE0000", result.Code);
        Assert.Equal(_clock.GetUtcNow().AddDays(7), result.ExpiresAt);
        var stored = Assert.Single(await _db.AllAsync<Invitation>());
        Assert.Equal("INVITE0000", stored.Code);
        Assert.Equal("new@example.com", stored.Email);
        Assert.Equal("for my sister", stored.Note);
        Assert.Equal(AdminId, stored.CreatedByUserId);
        Assert.Null(stored.UsedAt);
    }

    [Fact]
    public async Task An_open_invitation_needs_no_email_or_note()
    {
        await Create(null, " ");

        var stored = Assert.Single(await _db.AllAsync<Invitation>());
        Assert.Null(stored.Email);
        Assert.Null(stored.Note);
    }

    [Fact]
    public async Task A_malformed_email_is_refused()
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => Create("nope", null));

        Assert.Equal(ErrorCodes.InvalidEmail, error.Code);
        Assert.Empty(await _db.AllAsync<Invitation>());
    }

    [Fact]
    public async Task A_note_over_500_characters_is_refused()
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => Create(null, new string('x', 501)));

        Assert.Equal(ErrorCodes.InvitationNoteTooLong, error.Code);
    }

    [Fact]
    public async Task Lists_every_invitation_newest_first()
    {
        await _db.AddAsync(
            new Invitation { Id = Guid.NewGuid(), Code = "OLD", Email = "a@example.com", CreatedAt = TestClock.DefaultStart, ExpiresAt = TestClock.DefaultStart.AddDays(7), UsedAt = TestClock.DefaultStart.AddDays(1) },
            new Invitation { Id = Guid.NewGuid(), Code = "NEW", Note = "n", CreatedAt = TestClock.DefaultStart.AddDays(2), ExpiresAt = TestClock.DefaultStart.AddDays(9) });

        var result = await new ListInvitationsHandler(_db.New()).ExecuteAsync(TestContext.Current.CancellationToken, new ListInvitationsRequest());

        Assert.Equal(
            [
                new InvitationItem("NEW", null, "n", TestClock.DefaultStart.AddDays(2), TestClock.DefaultStart.AddDays(9), null),
                new InvitationItem("OLD", "a@example.com", null, TestClock.DefaultStart, TestClock.DefaultStart.AddDays(7), TestClock.DefaultStart.AddDays(1))
            ],
            result.Items);
    }
}
