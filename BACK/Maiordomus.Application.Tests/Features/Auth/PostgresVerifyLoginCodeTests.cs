using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Security;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Auth.RequestLoginCode;
using Maiordomus.Application.Features.Auth.VerifyLoginCode;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Auth;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Maiordomus.Application.Tests.Features.Auth;

/// <summary>
/// The SQL half of code verification: the conditional attempt UPDATE and the <c>xmin</c> token that
/// keeps a code single-use, which the in-memory database cannot reproduce. Runs only against a
/// disposable database named by MAIORDOMUS_TEST_CONNECTION_STRING; every test uses a fresh address.
/// </summary>
[Trait("Category", "Sql")]
public class PostgresVerifyLoginCodeTests
{
    private const string ConnectionStringVariable = "MAIORDOMUS_TEST_CONNECTION_STRING";
    private const string Code = "123456";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(value), $"{ConnectionStringVariable} is not set.");
        new DataBaseInitializer(value!, NullLogger<DataBaseInitializer>.Instance).Initialize();
        return value!;
    }

    /// <summary>With a barrier for the parallel requests; without one for arranging and asserting.</summary>
    private static Func<MaiordomusDbContext> Opener(string connectionString, Barrier? barrier = null)
    {
        var builder = new DbContextOptionsBuilder<MaiordomusDbContext>()
            .UseNpgsql(connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        if (barrier is not null)
        {
            builder.AddInterceptors(new FirstReadBarrier<LoginCode>(barrier));
        }

        var options = builder.Options;
        return () => new MaiordomusDbContext(options);
    }

    private static async Task<string> NewAccountWithCodeAsync(Func<MaiordomusDbContext> open)
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        var now = DateTimeOffset.UtcNow;
        await using var db = open();
        db.Add(new User { Id = Guid.NewGuid(), Email = email, CreatedAt = now });
        db.Add(new LoginCode
        {
            Id = Guid.NewGuid(),
            Email = email,
            CodeHash = TokenHash.LoginCode(email, Code),
            ExpiresAt = now.AddMinutes(10),
            CreatedAt = now
        });
        await db.SaveChangesAsync(Ct);
        return email;
    }

    private static async Task<LoginCode> StoredCodeAsync(Func<MaiordomusDbContext> open, string email)
    {
        await using var db = open();
        return await db.Set<LoginCode>().SingleAsync(c => c.Email == email, Ct);
    }

    /// <summary>Each call is one request: its own context, handler and counter, on a dedicated thread.</summary>
    private static async Task<Exception?[]> VerifyInParallelAsync(Func<MaiordomusDbContext> open, int count, string email, string code)
    {
        async Task<Exception?> VerifyOnce()
        {
            await using var db = open();
            var handler = new VerifyLoginCodeHandler(db, new PostgresLoginCodeAttempts(db), Options.Create(new AuthOptions()), TimeProvider.System, NullLogger<VerifyLoginCodeHandler>.Instance);
            try
            {
                await handler.ExecuteAsync(Ct, new VerifyLoginCodeRequest(email, code));
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        var tasks = Enumerable.Range(0, count)
            .Select(_ => Task.Factory.StartNew(VerifyOnce, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap())
            .ToList();
        return await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task Parallel_wrong_guesses_are_all_counted_up_to_the_limit()
    {
        const int guesses = 20;
        var cs = ConnectionString();
        var plain = Opener(cs);
        var email = await NewAccountWithCodeAsync(plain);
        using var barrier = new Barrier(guesses);

        var results = await VerifyInParallelAsync(Opener(cs, barrier), guesses, email, "000000");

        Assert.All(results, r => Assert.Equal(ErrorCodes.InvalidCode, Assert.IsType<BusinessException>(r).Code));
        Assert.Equal(new AuthOptions().MaxCodeAttempts, (await StoredCodeAsync(plain, email)).Attempts);
    }

    [Fact]
    public async Task Parallel_correct_submissions_sign_in_once()
    {
        const int submissions = 10;
        var cs = ConnectionString();
        var plain = Opener(cs);
        var email = await NewAccountWithCodeAsync(plain);
        using var barrier = new Barrier(submissions);

        var results = await VerifyInParallelAsync(Opener(cs, barrier), submissions, email, Code);

        Assert.Single(results, r => r is null);
        Assert.All(results.Where(r => r is not null), r => Assert.Equal(ErrorCodes.InvalidCode, Assert.IsType<BusinessException>(r).Code));
        Assert.NotNull((await StoredCodeAsync(plain, email)).ConsumedAt);
    }

    [Fact]
    public async Task Invited_new_address_signs_up_and_uses_the_invitation()
    {
        var cs = ConnectionString();
        var plain = Opener(cs);
        var now = DateTimeOffset.UtcNow;
        var email = $"{Guid.NewGuid():N}@example.com";
        var invitation = new Invitation
        {
            Id = Guid.NewGuid(),
            Code = Guid.NewGuid().ToString("N").ToUpperInvariant(),
            CreatedAt = now,
            ExpiresAt = now.AddDays(7)
        };
        // Admin and invitation in one save on purpose: EF must insert the user before the row that references it.
        await using (var db = plain())
        {
            var admin = new User { Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@example.com", IsAdmin = true, CreatedAt = now };
            db.Add(admin);
            invitation.CreatedByUserId = admin.Id;
            db.Add(invitation);
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = plain())
        {
            var request = new RequestLoginCodeHandler(db, new FixedSecrets(), Options.Create(new AuthOptions()), Options.Create(new AppOptions()), TimeProvider.System);
            await request.ExecuteAsync(Ct, new RequestLoginCodeRequest(email, invitation.Code.ToLowerInvariant(), null));
        }

        await using (var db = plain())
        {
            var verify = new VerifyLoginCodeHandler(db, new PostgresLoginCodeAttempts(db), Options.Create(new AuthOptions()), TimeProvider.System, NullLogger<VerifyLoginCodeHandler>.Instance);
            var response = await verify.ExecuteAsync(Ct, new VerifyLoginCodeRequest(email, Code));
            Assert.Equal(email, response.User.Email);
        }

        await using (var db = plain())
        {
            var user = await db.Set<User>().SingleAsync(u => u.Email == email, Ct);
            Assert.False(user.IsAdmin);
            var used = await db.Set<Invitation>().SingleAsync(i => i.Id == invitation.Id, Ct);
            Assert.NotNull(used.UsedAt);
            Assert.Equal(user.Id, used.UsedByUserId);
            Assert.NotNull((await StoredCodeAsync(plain, email)).ConsumedAt);
        }
    }
}
