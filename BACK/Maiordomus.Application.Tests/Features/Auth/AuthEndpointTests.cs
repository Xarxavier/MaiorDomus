using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Security;

namespace Maiordomus.Application.Tests.Features.Auth;

public class AuthEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Request_code_answers_204_and_queues_the_email_for_a_user()
    {
        using var factory = new TestHostFactory();
        await factory.SeedUserAsync("ana@example.com");
        var client = factory.CreateHttpsClient();

        var response = await client.PostAsJsonAsync("/api/auth/request-code", new { email = "ana@example.com" }, Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Matches(@"^\d{6}$", await factory.LatestCodeForAsync("ana@example.com"));
    }

    [Fact]
    public async Task Request_code_answers_the_same_204_for_an_unknown_address_and_sends_nothing()
    {
        using var factory = new TestHostFactory();
        var client = factory.CreateHttpsClient();

        var response = await client.PostAsJsonAsync("/api/auth/request-code", new { email = "stranger@example.com" }, Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(Ct));
        await using var db = factory.Db();
        Assert.Empty(db.Set<EmailOutboxMessage>());
    }

    [Fact]
    public async Task Request_code_with_a_malformed_address_answers_the_error_envelope()
    {
        using var factory = new TestHostFactory();
        var client = factory.CreateHttpsClient();

        var response = await client.PostAsJsonAsync("/api/auth/request-code", new { email = "nope" }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"code":400,"message":"msnInvalidEmail","msn":"msnBusinessException"}""", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Verify_with_a_wrong_code_answers_msnInvalidCode_in_the_envelope_and_sets_no_cookie()
    {
        using var factory = new TestHostFactory();
        await factory.SeedUserAsync("ana@example.com");
        var client = factory.CreateHttpsClient();
        await client.PostAsJsonAsync("/api/auth/request-code", new { email = "ana@example.com" }, Ct);

        var response = await client.PostAsJsonAsync("/api/auth/verify", new { email = "ana@example.com", code = "000000" }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"code":400,"message":"msnInvalidCode","msn":"msnBusinessException"}""", await response.Content.ReadAsStringAsync(Ct));
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Verify_returns_the_user_and_a_strict_secure_http_only_session_cookie()
    {
        using var factory = new TestHostFactory();
        var user = await factory.SeedUserAsync("ana@example.com");
        var client = factory.CreateHttpsClient();
        await client.PostAsJsonAsync("/api/auth/request-code", new { email = "ana@example.com" }, Ct);
        var code = await factory.LatestCodeForAsync("ana@example.com");

        var response = await client.PostAsJsonAsync("/api/auth/verify", new { email = "ana@example.com", code }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var me = body.RootElement.GetProperty("user");
        Assert.Equal(user.Id.ToString(), me.GetProperty("id").GetString());
        Assert.Equal("ana@example.com", me.GetProperty("email").GetString());
        Assert.False(me.GetProperty("isAdmin").GetBoolean());
        Assert.False(me.GetProperty("telegramLinked").GetBoolean());

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith(AuthSchemes.CookieName + "=", cookie);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("expires=", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Me_answers_401_without_a_session()
    {
        using var factory = new TestHostFactory();

        var response = await factory.CreateHttpsClient().GetAsync("/api/me", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Me_answers_the_signed_in_user_until_logout()
    {
        using var factory = new TestHostFactory();
        var client = await factory.SignedInClientAsync("ana@example.com");

        var me = await client.GetFromJsonAsync<JsonElement>("/api/me", Ct);
        Assert.Equal("ana@example.com", me.GetProperty("email").GetString());

        var logout = await client.PostAsync("/api/auth/logout", null, Ct);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Contains(logout.Headers.GetValues("Set-Cookie"), c => c.StartsWith(AuthSchemes.CookieName + "=;", StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/me", Ct)).StatusCode);
    }

    [Fact]
    public async Task The_bootstrap_admin_signs_in_without_invitation_and_is_admin()
    {
        using var factory = new TestHostFactory();
        var client = factory.CreateHttpsClient();
        await client.PostAsJsonAsync("/api/auth/request-code", new { email = TestHostFactory.AdminEmail }, Ct);
        var code = await factory.LatestCodeForAsync(TestHostFactory.AdminEmail);

        await client.PostAsJsonAsync("/api/auth/verify", new { email = TestHostFactory.AdminEmail, code }, Ct);

        var me = await client.GetFromJsonAsync<JsonElement>("/api/me", Ct);
        Assert.True(me.GetProperty("isAdmin").GetBoolean());
    }

    [Fact]
    public async Task Request_code_is_rate_limited_per_ip()
    {
        using var factory = new TestHostFactory();
        var client = factory.CreateHttpsClient();
        for (var i = 0; i < AuthRateLimits.RequestCodePermits; i++)
        {
            var allowed = await client.PostAsJsonAsync("/api/auth/request-code", new { email = "stranger@example.com" }, Ct);
            Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);
        }

        var limited = await client.PostAsJsonAsync("/api/auth/request-code", new { email = "stranger@example.com" }, Ct);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [Fact]
    public async Task Verify_is_rate_limited_per_ip()
    {
        using var factory = new TestHostFactory();
        var client = factory.CreateHttpsClient();
        for (var i = 0; i < AuthRateLimits.VerifyPermits; i++)
        {
            await client.PostAsJsonAsync("/api/auth/verify", new { email = "stranger@example.com", code = "000000" }, Ct);
        }

        var limited = await client.PostAsJsonAsync("/api/auth/verify", new { email = "stranger@example.com", code = "000000" }, Ct);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }
}
