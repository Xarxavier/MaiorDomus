using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Security;
using Maiordomus.Application.Features.Telegram.CreateLinkCode;
using Maiordomus.Application.Features.Telegram.GetTelegramChat;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Maiordomus.Application.Features.Telegram.UnlinkTelegram;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Telegram;

public class TelegramLinkHandlersTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FixedSecrets _secrets = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<CreateLinkCodeResponse> CreateCode(Guid user) =>
        new CreateLinkCodeHandler(_db.New(), _secrets, _clock).ExecuteAsync(Ct, new CreateLinkCodeRequest(user));

    private Task<LinkTelegramChatResponse> Link(long chat, string? code) =>
        new LinkTelegramChatHandler(_db.New(), _clock).ExecuteAsync(Ct, new LinkTelegramChatRequest(chat, code));

    private async Task<Guid?> Resolve(long chat) =>
        (await new ResolveTelegramChatHandler(_db.New()).ExecuteAsync(Ct, new ResolveTelegramChatRequest(chat))).UserId;

    private async Task<long?> ChatOf(Guid user) =>
        (await new GetTelegramChatHandler(_db.New()).ExecuteAsync(Ct, new GetTelegramChatRequest(user))).ChatId;

    [Fact]
    public async Task A_link_code_is_stored_hashed_and_expires_in_fifteen_minutes()
    {
        var result = await CreateCode(Ana);

        Assert.Equal("INVITE0000", result.Code);
        Assert.Equal(_clock.GetUtcNow() + CreateLinkCodeHandler.Lifetime, result.ExpiresAt);
        Assert.Equal(TimeSpan.FromMinutes(15), CreateLinkCodeHandler.Lifetime);
        var stored = Assert.Single(await _db.AllAsync<TelegramLinkCode>());
        Assert.Equal(Ana, stored.UserId);
        Assert.Equal(TokenHash.Sha256("INVITE0000"), stored.CodeHash);
        Assert.Equal(result.ExpiresAt, stored.ExpiresAt);
        Assert.Null(stored.UsedAt);
    }

    [Fact]
    public async Task A_new_code_retires_the_users_unused_codes()
    {
        await CreateCode(Ana);
        await CreateCode(Bob);

        var second = await CreateCode(Ana);

        var codes = await _db.AllAsync<TelegramLinkCode>();
        Assert.Equal(2, codes.Count);
        Assert.Contains(codes, c => c.UserId == Ana && c.CodeHash == TokenHash.Sha256(second.Code));
        Assert.False((await Link(100, "INVITE0000")).Linked);
    }

    [Fact]
    public async Task A_valid_code_links_the_chat_once()
    {
        var code = await CreateCode(Ana);
        _clock.Advance(TimeSpan.FromMinutes(1));

        var linked = await Link(100, $"  {code.Code.ToLowerInvariant()} ");
        var reused = await Link(200, code.Code);

        Assert.True(linked.Linked);
        Assert.False(reused.Linked);
        var link = Assert.Single(await _db.AllAsync<TelegramLink>());
        Assert.Equal(Ana, link.UserId);
        Assert.Equal(100, link.ChatId);
        Assert.Equal(_clock.GetUtcNow(), link.LinkedAt);
        Assert.Equal(_clock.GetUtcNow(), Assert.Single(await _db.AllAsync<TelegramLinkCode>()).UsedAt);
        Assert.Equal(Ana, await Resolve(100));
        Assert.Null(await Resolve(200));
        Assert.Equal(100, await ChatOf(Ana));
    }

    [Fact]
    public async Task An_expired_or_unknown_code_links_nothing()
    {
        var code = await CreateCode(Ana);
        _clock.Advance(CreateLinkCodeHandler.Lifetime);

        Assert.False((await Link(100, code.Code)).Linked);
        Assert.False((await Link(100, "NOPE")).Linked);
        Assert.False((await Link(100, null)).Linked);
        Assert.Empty(await _db.AllAsync<TelegramLink>());
    }

    [Fact]
    public async Task Linking_again_moves_the_user_to_the_new_chat()
    {
        await Link(100, (await CreateCode(Ana)).Code);

        await Link(200, (await CreateCode(Ana)).Code);

        var link = Assert.Single(await _db.AllAsync<TelegramLink>());
        Assert.Equal(200, link.ChatId);
        Assert.Null(await Resolve(100));
    }

    [Fact]
    public async Task A_chat_speaks_for_one_user_only()
    {
        await Link(100, (await CreateCode(Ana)).Code);

        await Link(100, (await CreateCode(Bob)).Code);

        var link = Assert.Single(await _db.AllAsync<TelegramLink>());
        Assert.Equal(Bob, link.UserId);
        Assert.Equal(Bob, await Resolve(100));
        Assert.Null(await ChatOf(Ana));
    }

    [Fact]
    public async Task Unlink_removes_only_the_users_link()
    {
        await Link(100, (await CreateCode(Ana)).Code);
        await Link(200, (await CreateCode(Bob)).Code);

        await new UnlinkTelegramHandler(_db.New()).ExecuteAsync(Ct, new UnlinkTelegramRequest(Ana));
        await new UnlinkTelegramHandler(_db.New()).ExecuteAsync(Ct, new UnlinkTelegramRequest(Ana));

        var link = Assert.Single(await _db.AllAsync<TelegramLink>());
        Assert.Equal(Bob, link.UserId);
        Assert.Null(await Resolve(100));
    }
}
