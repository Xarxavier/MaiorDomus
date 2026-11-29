using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Security;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Tokens.CreateToken;
using Maiordomus.Application.Features.Tokens.ListTokens;
using Maiordomus.Application.Features.Tokens.ResolveToken;
using Maiordomus.Application.Features.Tokens.RevokeToken;
using Maiordomus.Application.Tests.Features.Telegram;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Tokens;

public class TokenHandlersTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FixedSecrets _secrets = new();
    private readonly TelegramUpdateHandlerTests.FakeAgentRelay _relay = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<CreateTokenResponse> Create(Guid user, string? name) =>
        new CreateTokenHandler(_db.New(), _secrets, _clock).ExecuteAsync(Ct, new CreateTokenRequest(user, name));

    private Task<ResolveTokenResponse?> Resolve(string? token) =>
        new ResolveTokenHandler(_db.New(), _clock).ExecuteAsync(Ct, new ResolveTokenRequest(token));

    private Task<RevokeTokenResponse> Revoke(Guid user, Guid id) =>
        new RevokeTokenHandler(_db.New(), _clock, _relay).ExecuteAsync(Ct, new RevokeTokenRequest(user, id));

    [Fact]
    public async Task Creates_a_prefixed_token_and_stores_only_its_hash()
    {
        var result = await Create(Ana, "  laptop ");

        Assert.Equal("mdt_test-token-0", result.Token);
        Assert.Equal("laptop", result.Name);
        Assert.Equal(_clock.GetUtcNow(), result.CreatedAt);
        var stored = Assert.Single(await _db.AllAsync<PersonalAccessToken>());
        Assert.Equal(result.Id, stored.Id);
        Assert.Equal(Ana, stored.UserId);
        Assert.Equal(TokenHash.Sha256(result.Token), stored.TokenHash);
        Assert.DoesNotContain(result.Token, stored.TokenHash);
    }

    [Theory]
    [InlineData(null, ErrorCodes.TokenNameRequired)]
    [InlineData("   ", ErrorCodes.TokenNameRequired)]
    [InlineData("xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx", ErrorCodes.TokenNameTooLong)]
    public async Task Refuses_a_bad_name(string? name, string code)
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => Create(Ana, name));

        Assert.Equal(code, error.Code);
        Assert.Empty(await _db.AllAsync<PersonalAccessToken>());
    }

    [Fact]
    public async Task Lists_only_the_callers_live_tokens_newest_first()
    {
        var first = await Create(Ana, "first");
        _clock.Advance(TimeSpan.FromMinutes(1));
        var second = await Create(Ana, "second");
        var revoked = await Create(Ana, "revoked");
        await Create(Bob, "bob's");
        await Revoke(Ana, revoked.Id);

        var result = await new ListTokensHandler(_db.New()).ExecuteAsync(Ct, new ListTokensRequest(Ana));

        Assert.Equal([second.Id, first.Id], result.Items.Select(t => t.Id));
        Assert.Equal("second", result.Items[0].Name);
        Assert.Null(result.Items[0].LastUsedAt);
    }

    [Fact]
    public async Task Resolves_a_live_token_and_records_its_use()
    {
        var created = await Create(Ana, "laptop");

        var resolved = await Resolve(created.Token);

        Assert.Equal(new ResolveTokenResponse(Ana, created.Id), resolved);
        Assert.Equal(_clock.GetUtcNow(), Assert.Single(await _db.AllAsync<PersonalAccessToken>()).LastUsedAt);
    }

    [Fact]
    public async Task Last_use_is_recorded_at_minute_precision()
    {
        var created = await Create(Ana, "laptop");
        await Resolve(created.Token);
        var firstUse = _clock.GetUtcNow();

        _clock.Advance(TimeSpan.FromSeconds(30));
        await Resolve(created.Token);
        Assert.Equal(firstUse, Assert.Single(await _db.AllAsync<PersonalAccessToken>()).LastUsedAt);

        _clock.Advance(TimeSpan.FromSeconds(30));
        await Resolve(created.Token);
        Assert.Equal(_clock.GetUtcNow(), Assert.Single(await _db.AllAsync<PersonalAccessToken>()).LastUsedAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mdt_unknown")]
    [InlineData("ghp_not-ours")]
    public async Task Unknown_or_foreign_tokens_resolve_to_nobody(string? token)
    {
        await Create(Ana, "laptop");

        Assert.Null(await Resolve(token));
    }

    [Fact]
    public async Task A_revoked_token_stops_resolving()
    {
        var created = await Create(Ana, "laptop");

        await Revoke(Ana, created.Id);

        Assert.Null(await Resolve(created.Token));
        Assert.Equal(_clock.GetUtcNow(), Assert.Single(await _db.AllAsync<PersonalAccessToken>()).RevokedAt);
        Assert.Equal([created.Id], _relay.DisconnectedTokens);
    }

    [Fact]
    public async Task Another_users_token_cannot_be_revoked()
    {
        var created = await Create(Ana, "laptop");

        var error = await Assert.ThrowsAsync<NotFoundException>(() => Revoke(Bob, created.Id));

        Assert.Equal(ErrorCodes.TokenNotFound, error.Code);
        Assert.Null(Assert.Single(await _db.AllAsync<PersonalAccessToken>()).RevokedAt);
        Assert.Empty(_relay.DisconnectedTokens);
    }
}
