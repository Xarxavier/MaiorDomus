using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Auth.GetMe;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Auth;

public class GetMeHandlerTests
{
    private readonly TestDb _db = new();

    [Fact]
    public async Task Returns_the_user()
    {
        var user = new User { Id = Guid.NewGuid(), Email = "ana@example.com", DisplayName = "Ana", IsAdmin = true, CreatedAt = TestClock.DefaultStart };
        await _db.AddAsync(user);

        var me = await new GetMeHandler(_db.New()).ExecuteAsync(TestContext.Current.CancellationToken, new GetMeRequest(user.Id));

        Assert.Equal(new GetMeResponse(user.Id, "ana@example.com", "Ana", true, false, TestClock.DefaultStart), me);
    }

    [Fact]
    public async Task Returns_null_for_an_account_that_no_longer_exists()
    {
        var me = await new GetMeHandler(_db.New()).ExecuteAsync(TestContext.Current.CancellationToken, new GetMeRequest(Guid.NewGuid()));

        Assert.Null(me);
    }
}
