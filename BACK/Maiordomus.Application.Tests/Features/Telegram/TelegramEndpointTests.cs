using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Maiordomus.Application.Tests.Features.Telegram;

public class TelegramEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TestHostFactory EnabledBot()
    {
        var factory = new TestHostFactory();
        factory.TestServices = services =>
        {
            services.RemoveAll<ITelegramBotInfo>();
            services.AddSingleton<ITelegramBotInfo>(new FakeBotInfo());
        };
        return factory;
    }

    [Fact]
    public async Task Link_code_returns_a_deep_link_and_linking_shows_in_me_until_unlinked()
    {
        using var factory = EnabledBot();
        var session = await factory.SignedInClientAsync("ana@example.com");

        var response = await session.PostAsync("/api/telegram/link-code", null, Ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var code = body.GetProperty("code").GetString()!;
        Assert.Equal($"https://t.me/{FakeBotInfo.Username}?start={code}", body.GetProperty("deepLink").GetString());
        Assert.True(body.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(14));
        Assert.False((await session.GetFromJsonAsync<JsonElement>("/api/me", Ct)).GetProperty("telegramLinked").GetBoolean());

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var linked = await scope.ServiceProvider.GetRequiredService<ILinkTelegramChatHandler>().ExecuteAsync(Ct, new LinkTelegramChatRequest(100, code));
            Assert.True(linked.Linked);
        }

        Assert.True((await session.GetFromJsonAsync<JsonElement>("/api/me", Ct)).GetProperty("telegramLinked").GetBoolean());

        var unlinked = await session.DeleteAsync("/api/telegram/link", Ct);

        Assert.Equal(HttpStatusCode.NoContent, unlinked.StatusCode);
        Assert.False((await session.GetFromJsonAsync<JsonElement>("/api/me", Ct)).GetProperty("telegramLinked").GetBoolean());
        await using var db = factory.Db();
        Assert.Empty(db.Set<TelegramLink>());
    }

    [Fact]
    public async Task Without_a_bot_token_link_code_answers_telegram_disabled()
    {
        using var factory = new TestHostFactory();
        var session = await factory.SignedInClientAsync("ana@example.com");

        var body = await (await session.PostAsync("/api/telegram/link-code", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Equal("msnTelegramDisabled", body.GetProperty("message").GetString());
        await using var db = factory.Db();
        Assert.Empty(db.Set<TelegramLinkCode>());
    }

    [Fact]
    public async Task A_personal_access_token_cannot_request_a_link_code()
    {
        using var factory = EnabledBot();
        var session = await factory.SignedInClientAsync("ana@example.com");
        var token = (await (await session.PostAsJsonAsync("/api/tokens", new { name = "agent" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()!;
        var bearer = factory.CreateHttpsClient();
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await bearer.PostAsync("/api/telegram/link-code", null, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Anonymous_callers_are_rejected()
    {
        using var factory = EnabledBot();
        var client = factory.CreateHttpsClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/telegram/link-code", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync("/api/telegram/link", Ct)).StatusCode);
    }

    [Fact]
    public void With_a_bot_token_the_bot_is_registered_and_the_test_host_never_polls()
    {
        using var factory = new TestHostFactory();
        factory.Settings["Telegram:BotToken"] = "123456:test-bot-token";

        Assert.True(factory.Services.GetRequiredService<ITelegramBotInfo>().Enabled);
        Assert.DoesNotContain(factory.Services.GetServices<IHostedService>(), s => s is TelegramPollingService);
    }

    private sealed class FakeBotInfo : ITelegramBotInfo
    {
        public const string Username = "MaiordomusTestBot";

        public bool Enabled => true;

        public Task<string?> GetUsernameAsync(CancellationToken ct) => Task.FromResult<string?>(Username);
    }
}
