using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Security;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Auth.RequestLoginCode;
using Maiordomus.Application.Tests.Support;
using Microsoft.Extensions.Options;

namespace Maiordomus.Application.Tests.Features.Auth;

public class RequestLoginCodeHandlerTests
{
    private const string Admin = "admin@example.com";

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private Task Request(string? email, string? invitation = null)
    {
        var handler = new RequestLoginCodeHandler(
            _db.New(),
            new FixedSecrets(),
            Options.Create(new AuthOptions { AdminEmail = Admin }),
            Options.Create(new AppOptions { PublicBaseUrl = "https://maiordomus.example.com" }),
            _clock);
        return handler.ExecuteAsync(TestContext.Current.CancellationToken, new RequestLoginCodeRequest(email, invitation, "127.0.0.1"));
    }

    private static User UserWith(string email) => new() { Id = Guid.NewGuid(), Email = email, CreatedAt = TestClock.DefaultStart };

    [Fact]
    public async Task Queues_a_hashed_code_and_its_email_for_an_existing_user()
    {
        await _db.AddAsync(UserWith("ana@example.com"));

        await Request("  Ana@example.com ");

        var code = Assert.Single(await _db.AllAsync<LoginCode>());
        Assert.Equal("ana@example.com", code.Email);
        Assert.Equal(TokenHash.LoginCode("ana@example.com", "123456"), code.CodeHash);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(10), code.ExpiresAt);
        Assert.Null(code.InvitationId);
        Assert.Equal("127.0.0.1", code.RequestedFromIp);

        var email = Assert.Single(await _db.AllAsync<EmailOutboxMessage>());
        Assert.Equal("ana@example.com", email.ToAddress);
        Assert.Equal(LoginCodeEmail.Subject, email.Subject);
        Assert.Contains("123456", email.TextBody);
        Assert.Contains("https://maiordomus.example.com", email.TextBody);
        Assert.Equal(_clock.GetUtcNow(), email.NextAttemptAt);
    }

    [Fact]
    public async Task Queues_nothing_for_an_unknown_address_without_invitation()
    {
        await Request("stranger@example.com");

        Assert.Empty(await _db.AllAsync<LoginCode>());
        Assert.Empty(await _db.AllAsync<EmailOutboxMessage>());
    }

    [Fact]
    public async Task The_bootstrap_admin_always_gets_a_code()
    {
        await Request("ADMIN@example.com");

        Assert.Equal(Admin, Assert.Single(await _db.AllAsync<LoginCode>()).Email);
        Assert.Single(await _db.AllAsync<EmailOutboxMessage>());
    }

    [Fact]
    public async Task A_valid_invitation_entitles_a_new_address_and_is_remembered_on_the_code()
    {
        var invitation = new Invitation { Id = Guid.NewGuid(), Code = "WELCOME1", CreatedAt = TestClock.DefaultStart, ExpiresAt = TestClock.DefaultStart.AddDays(1) };
        await _db.AddAsync(invitation);

        await Request("new@example.com", " welcome1 ");

        Assert.Equal(invitation.Id, Assert.Single(await _db.AllAsync<LoginCode>()).InvitationId);
        Assert.Single(await _db.AllAsync<EmailOutboxMessage>());
    }

    [Theory]
    [InlineData("other@example.com", false, false)]
    [InlineData(null, true, false)]
    [InlineData(null, false, true)]
    public async Task An_unusable_invitation_is_ignored(string? boundTo, bool used, bool expired)
    {
        await _db.AddAsync(new Invitation
        {
            Id = Guid.NewGuid(),
            Code = "WELCOME1",
            Email = boundTo,
            CreatedAt = TestClock.DefaultStart,
            ExpiresAt = expired ? TestClock.DefaultStart : TestClock.DefaultStart.AddDays(1),
            UsedAt = used ? TestClock.DefaultStart : null
        });

        await Request("new@example.com", "WELCOME1");

        Assert.Empty(await _db.AllAsync<LoginCode>());
        Assert.Empty(await _db.AllAsync<EmailOutboxMessage>());
    }

    [Fact]
    public async Task A_new_request_retires_the_older_live_codes()
    {
        await _db.AddAsync(UserWith("ana@example.com"));
        await Request("ana@example.com");
        _clock.Advance(TimeSpan.FromMinutes(1));

        await Request("ana@example.com");

        var codes = (await _db.AllAsync<LoginCode>()).OrderBy(c => c.CreatedAt).ToList();
        Assert.Equal(2, codes.Count);
        Assert.Equal(_clock.GetUtcNow(), codes[0].ConsumedAt);
        Assert.Null(codes[1].ConsumedAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-email")]
    [InlineData("Ana <ana@example.com>")]
    [InlineData("ana@localhost")]
    public async Task A_malformed_address_is_refused(string? email)
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => Request(email));

        Assert.Equal(ErrorCodes.InvalidEmail, error.Code);
        Assert.Empty(await _db.AllAsync<LoginCode>());
    }
}
