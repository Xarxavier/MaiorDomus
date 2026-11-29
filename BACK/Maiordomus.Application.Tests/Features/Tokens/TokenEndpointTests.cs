using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Tokens;

public class TokenEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpClient Bearer(TestHostFactory factory, string token)
    {
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task A_token_created_with_the_session_authenticates_as_its_owner()
    {
        using var factory = new TestHostFactory();
        var session = await factory.SignedInClientAsync("ana@example.com");

        var created = await (await session.PostAsJsonAsync("/api/tokens", new { name = "laptop" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var token = created.GetProperty("token").GetString()!;
        Assert.StartsWith("mdt_", token);
        Assert.Equal("laptop", created.GetProperty("name").GetString());

        var me = await Bearer(factory, token).GetFromJsonAsync<JsonElement>("/api/me", Ct);
        Assert.Equal("ana@example.com", me.GetProperty("email").GetString());

        var list = await session.GetFromJsonAsync<JsonElement>("/api/tokens", Ct);
        var item = Assert.Single(list.EnumerateArray());
        Assert.Equal(created.GetProperty("id").GetString(), item.GetProperty("id").GetString());
        Assert.False(item.TryGetProperty("token", out _));
        Assert.NotEqual(JsonValueKind.Null, item.GetProperty("lastUsedAt").ValueKind);
    }

    [Fact]
    public async Task Tokens_cannot_mint_tokens()
    {
        using var factory = new TestHostFactory();
        var session = await factory.SignedInClientAsync("ana@example.com");
        var token = (await (await session.PostAsJsonAsync("/api/tokens", new { name = "laptop" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()!;

        var response = await Bearer(factory, token).PostAsJsonAsync("/api/tokens", new { name = "another" }, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_revoked_token_is_rejected()
    {
        using var factory = new TestHostFactory();
        var session = await factory.SignedInClientAsync("ana@example.com");
        var created = await (await session.PostAsJsonAsync("/api/tokens", new { name = "laptop" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        var revoked = await session.DeleteAsync($"/api/tokens/{created.GetProperty("id").GetString()}", Ct);

        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Bearer(factory, created.GetProperty("token").GetString()!).GetAsync("/api/me", Ct)).StatusCode);
        Assert.Empty((await session.GetFromJsonAsync<JsonElement>("/api/tokens", Ct)).EnumerateArray());
    }

    [Fact]
    public async Task Revoking_someone_elses_token_is_a_404()
    {
        using var factory = new TestHostFactory();
        var ana = await factory.SignedInClientAsync("ana@example.com");
        var bob = await factory.SignedInClientAsync("bob@example.com");
        var created = await (await ana.PostAsJsonAsync("/api/tokens", new { name = "laptop" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        var response = await bob.DeleteAsync($"/api/tokens/{created.GetProperty("id").GetString()}", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("""{"code":400,"message":"msnTokenNotFound","msn":"msnBusinessException"}""", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_missing_name_answers_msnTokenNameRequired()
    {
        using var factory = new TestHostFactory();
        var session = await factory.SignedInClientAsync("ana@example.com");

        var response = await session.PostAsJsonAsync("/api/tokens", new { name = " " }, Ct);

        Assert.Equal("""{"code":400,"message":"msnTokenNameRequired","msn":"msnBusinessException"}""", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task An_unknown_bearer_token_is_401()
    {
        using var factory = new TestHostFactory();

        var response = await Bearer(factory, "mdt_unknown").GetAsync("/api/tokens", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
