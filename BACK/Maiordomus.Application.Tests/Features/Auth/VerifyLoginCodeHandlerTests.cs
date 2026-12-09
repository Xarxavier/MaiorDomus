using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Security;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Auth.VerifyLoginCode;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Auth;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Maiordomus.Application.Tests.Features.Auth;

public class VerifyLoginCodeHandlerTests
{
    private const string Admin = "admin@example.com";
    private const string Code = "123456";

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private Task<VerifyLoginCodeResponse> Verify(string email, string code) =>
        Handler(_db.New()).ExecuteAsync(TestContext.Current.CancellationToken, new VerifyLoginCodeRequest(email, code));

    private VerifyLoginCodeHandler Handler(MaiordomusDbContext db) =>
        new(db, new InMemoryLoginCodeAttempts(db), Options.Create(new AuthOptions { AdminEmail = Admin }), _clock, NullLogger<VerifyLoginCodeHandler>.Instance);

    private async Task<LoginCode> StoreCode(string email, Guid? invitationId = null, int attempts = 0)
    {
        var row = new LoginCode
        {
            Id = Guid.NewGuid(),
            Email = email,
            CodeHash = TokenHash.LoginCode(email, Code),
            InvitationId = invitationId,
            Attempts = attempts,
            ExpiresAt = _clock.GetUtcNow().AddMinutes(10),
            CreatedAt = _clock.GetUtcNow()
        };
        await _db.AddAsync(row);
        return row;
    }

    private async Task<User> StoreUser(string email)
    {
        var user = new User { Id = Guid.NewGuid(), Email = email, DisplayName = "Ana", CreatedAt = TestClock.DefaultStart.AddDays(-3) };
        await _db.AddAsync(user);
        return user;
    }

    private async Task AssertRejected(string email, string code)
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => Verify(email, code));
        Assert.Equal(ErrorCodes.InvalidCode, error.Code);
    }

    [Fact]
    public async Task Signing_in_reports_a_linked_Telegram_account()
    {
        var user = await StoreUser("ana@example.com");
        await _db.AddAsync(new TelegramLink { UserId = user.Id, ChatId = 42, LinkedAt = TestClock.DefaultStart });
        await StoreCode("ana@example.com");

        var result = await Verify("ana@example.com", Code);

        Assert.True(result.User.TelegramLinked);
    }

    [Fact]
    public async Task A_correct_code_proves_the_user_and_is_consumed()
    {
        var user = await StoreUser("ana@example.com");
        await StoreCode("ana@example.com");

        var result = await Verify(" Ana@example.com ", Code);

        Assert.Equal(user.Id, result.User.Id);
        Assert.Equal("ana@example.com", result.User.Email);
        Assert.Equal("Ana", result.User.DisplayName);
        Assert.False(result.User.IsAdmin);
        Assert.False(result.User.TelegramLinked);
        Assert.Equal(user.CreatedAt, result.User.CreatedAt);
        Assert.Equal(_clock.GetUtcNow(), Assert.Single(await _db.AllAsync<LoginCode>()).ConsumedAt);
        Assert.Equal(_clock.GetUtcNow(), Assert.Single(await _db.AllAsync<User>()).LastLoginAt);
    }

    [Fact]
    public async Task A_used_code_cannot_be_used_again()
    {
        await StoreUser("ana@example.com");
        await StoreCode("ana@example.com");
        await Verify("ana@example.com", Code);

        await AssertRejected("ana@example.com", Code);
    }

    [Fact]
    public async Task A_wrong_code_is_rejected_and_counted()
    {
        await StoreUser("ana@example.com");
        await StoreCode("ana@example.com");

        await AssertRejected("ana@example.com", "654321");

        var stored = Assert.Single(await _db.AllAsync<LoginCode>());
        Assert.Equal(1, stored.Attempts);
        Assert.Null(stored.ConsumedAt);
    }

    [Fact]
    public async Task After_five_wrong_attempts_even_the_right_code_fails()
    {
        await StoreUser("ana@example.com");
        await StoreCode("ana@example.com");
        for (var i = 0; i < 5; i++)
        {
            await AssertRejected("ana@example.com", "000000");
        }

        await AssertRejected("ana@example.com", Code);

        Assert.Equal(5, Assert.Single(await _db.AllAsync<LoginCode>()).Attempts);
    }

    [Fact]
    public async Task Parallel_wrong_guesses_are_all_counted_up_to_the_limit()
    {
        const int guesses = 20;
        await StoreUser("ana@example.com");
        await StoreCode("ana@example.com");

        // Every guess reads the code before any of them writes, like a burst of parallel requests.
        using var barrier = new Barrier(guesses);
        var open = _db.With(new FirstReadBarrier<LoginCode>(barrier));
        var results = await RunInParallel(guesses, () => VerifyOn(open(), "000000"));

        Assert.All(results, r => Assert.Equal(ErrorCodes.InvalidCode, Assert.IsType<BusinessException>(r).Code));
        Assert.Equal(new AuthOptions().MaxCodeAttempts, Assert.Single(await _db.AllAsync<LoginCode>()).Attempts);
        await AssertRejected("ana@example.com", Code);
    }

    private async Task<Exception?> VerifyOn(MaiordomusDbContext db, string code)
    {
        await using (db)
        {
            try
            {
                await Handler(db).ExecuteAsync(TestContext.Current.CancellationToken, new VerifyLoginCodeRequest("ana@example.com", code));
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }
    }

    /// <summary>Dedicated threads, so blocking on the read barrier never starves the thread pool.</summary>
    private static async Task<Exception?[]> RunInParallel(int count, Func<Task<Exception?>> action)
    {
        var tasks = Enumerable.Range(0, count)
            .Select(_ => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap())
            .ToList();
        return await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task An_expired_code_is_rejected()
    {
        await StoreUser("ana@example.com");
        await StoreCode("ana@example.com");
        _clock.Advance(TimeSpan.FromMinutes(10));

        await AssertRejected("ana@example.com", Code);
    }

    [Fact]
    public async Task A_code_of_another_address_never_matches()
    {
        await StoreUser("ana@example.com");
        await StoreUser("bob@example.com");
        await StoreCode("ana@example.com");

        await AssertRejected("bob@example.com", Code);
    }

    [Fact]
    public async Task First_sign_in_through_an_invitation_creates_the_user_and_uses_the_invitation()
    {
        var invitation = new Invitation { Id = Guid.NewGuid(), Code = "WELCOME1", CreatedAt = TestClock.DefaultStart, ExpiresAt = TestClock.DefaultStart.AddDays(7) };
        await _db.AddAsync(invitation);
        await StoreCode("new@example.com", invitation.Id);

        var result = await Verify("new@example.com", Code);

        var user = Assert.Single(await _db.AllAsync<User>());
        Assert.Equal(user.Id, result.User.Id);
        Assert.Equal("new@example.com", user.Email);
        Assert.False(user.IsAdmin);
        Assert.Equal(_clock.GetUtcNow(), user.CreatedAt);
        var used = Assert.Single(await _db.AllAsync<Invitation>());
        Assert.Equal(_clock.GetUtcNow(), used.UsedAt);
        Assert.Equal(user.Id, used.UsedByUserId);
    }

    [Fact]
    public async Task An_invitation_used_in_the_meantime_creates_nobody()
    {
        var invitation = new Invitation
        {
            Id = Guid.NewGuid(), Code = "WELCOME1", CreatedAt = TestClock.DefaultStart,
            ExpiresAt = TestClock.DefaultStart.AddDays(7), UsedAt = TestClock.DefaultStart
        };
        await _db.AddAsync(invitation);
        await StoreCode("new@example.com", invitation.Id);

        await AssertRejected("new@example.com", Code);

        Assert.Empty(await _db.AllAsync<User>());
        Assert.Null(Assert.Single(await _db.AllAsync<LoginCode>()).ConsumedAt);
    }

    [Fact]
    public async Task The_bootstrap_admin_is_created_as_admin_on_first_sign_in()
    {
        await StoreCode(Admin);

        var result = await Verify(Admin, Code);

        Assert.True(result.User.IsAdmin);
        Assert.True(Assert.Single(await _db.AllAsync<User>()).IsAdmin);
    }

    [Theory]
    [InlineData("nobody@example.com", Code)]
    [InlineData("not-an-email", Code)]
    [InlineData("ana@example.com", "")]
    [InlineData("ana@example.com", "12345678901234567")]
    public async Task Anything_unproven_is_the_same_rejection(string email, string code)
    {
        await StoreUser("ana@example.com");
        await StoreCode("ana@example.com");

        await AssertRejected(email, code);
    }
}
