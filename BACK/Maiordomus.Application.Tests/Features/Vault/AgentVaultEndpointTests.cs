using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Maiordomus.Application.Features.Vault.SaveVault;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Endpoints.Agent;

namespace Maiordomus.Application.Tests.Features.Vault;

public class AgentVaultEndpointTests
{
    private const string Path = "/api/agent/vault";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(HttpClient Session, HttpClient Bearer)> ClientsAsync(TestHostFactory factory, string email)
    {
        var session = await factory.SignedInClientAsync(email);
        var created = await (await session.PostAsJsonAsync("/api/tokens", new { name = "pc" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var bearer = factory.CreateHttpsClient();
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.GetProperty("token").GetString());
        return (session, bearer);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, int expectedRevision, string? blob) =>
        client.PutAsJsonAsync(Path, new { expectedRevision, blob }, Ct);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    [Fact]
    public async Task Without_a_vault_get_answers_404_with_the_error_code()
    {
        using var factory = new TestHostFactory();
        var (_, bearer) = await ClientsAsync(factory, "ana@example.com");

        var response = await bearer.GetAsync(Path, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("msnVaultNotFound", (await JsonAsync(response)).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Put_then_get_round_trips_the_blob_with_its_revision()
    {
        using var factory = new TestHostFactory();
        var (_, bearer) = await ClientsAsync(factory, "ana@example.com");

        var created = await PutAsync(bearer, 0, "envelope-1");
        var updated = await PutAsync(bearer, 1, "envelope-2");
        var read = await bearer.GetAsync(Path, Ct);

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(1, (await JsonAsync(created)).GetProperty("revision").GetInt32());
        Assert.Equal(2, (await JsonAsync(updated)).GetProperty("revision").GetInt32());
        var body = await JsonAsync(read);
        Assert.Equal(2, body.GetProperty("revision").GetInt32());
        Assert.Equal("envelope-2", body.GetProperty("blob").GetString());
    }

    [Fact]
    public async Task A_stale_revision_answers_409_with_the_conflict_code()
    {
        using var factory = new TestHostFactory();
        var (_, bearer) = await ClientsAsync(factory, "ana@example.com");
        await PutAsync(bearer, 0, "envelope-1");

        var response = await PutAsync(bearer, 0, "envelope-from-another-pc");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("msnVaultRevisionConflict", (await JsonAsync(response)).GetProperty("message").GetString());
        Assert.Equal("envelope-1", (await JsonAsync(await bearer.GetAsync(Path, Ct))).GetProperty("blob").GetString());
    }

    [Fact]
    public async Task An_oversized_blob_is_a_business_error_and_stores_nothing()
    {
        using var factory = new TestHostFactory();
        var (_, bearer) = await ClientsAsync(factory, "ana@example.com");

        var response = await PutAsync(bearer, 0, new string('x', SaveVaultHandler.MaxBlobLength + 1));

        Assert.Equal("msnVaultBlobTooLarge", (await JsonAsync(response)).GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await bearer.GetAsync(Path, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_body_over_the_request_limit_is_refused_with_413_before_parsing()
    {
        using var factory = new TestHostFactory();
        var (_, bearer) = await ClientsAsync(factory, "ana@example.com");
        var huge = new string('x', AgentVaultEndpoint.MaxRequestBytes);

        var response = await PutAsync(bearer, 0, huge);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("msnVaultBlobTooLarge", (await JsonAsync(response)).GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await bearer.GetAsync(Path, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_chunked_body_without_length_is_still_cut_at_the_limit()
    {
        using var factory = new TestHostFactory();
        var (_, bearer) = await ClientsAsync(factory, "ana@example.com");
        var json = System.Text.Encoding.UTF8.GetBytes($$"""{"expectedRevision":0,"blob":"{{new string('x', AgentVaultEndpoint.MaxRequestBytes)}}"}""");
        var content = new StreamContent(new MemoryStream(json));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Put, Path) { Content = content };
        request.Headers.TransferEncodingChunked = true;

        var response = await bearer.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task A_malformed_body_is_a_bad_request()
    {
        using var factory = new TestHostFactory();
        var (_, bearer) = await ClientsAsync(factory, "ana@example.com");

        var response = await bearer.PutAsync(Path, new StringContent("{not json", System.Text.Encoding.UTF8, "application/json"), Ct);

        Assert.Equal("msnBadRequest", (await JsonAsync(response)).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Writes_are_rate_limited_per_user()
    {
        using var factory = new TestHostFactory();
        var (_, ana) = await ClientsAsync(factory, "ana@example.com");
        var (_, bob) = await ClientsAsync(factory, "bob@example.com");

        for (var i = 0; i < AgentVaultEndpoint.WritesPerHour; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await PutAsync(ana, i, $"envelope-{i}")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await PutAsync(ana, AgentVaultEndpoint.WritesPerHour, "one too many")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ana.GetAsync(Path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(bob, 0, "bob")).StatusCode);
    }

    [Fact]
    public async Task Each_token_only_sees_and_writes_its_owners_vault()
    {
        using var factory = new TestHostFactory();
        var (_, ana) = await ClientsAsync(factory, "ana@example.com");
        var (_, bob) = await ClientsAsync(factory, "bob@example.com");
        await PutAsync(ana, 0, "ana-envelope");

        var bobRead = await bob.GetAsync(Path, Ct);
        var bobWrite = await PutAsync(bob, 0, "bob-envelope");

        Assert.Equal(HttpStatusCode.NotFound, bobRead.StatusCode);
        Assert.Equal(1, (await JsonAsync(bobWrite)).GetProperty("revision").GetInt32());
        Assert.Equal("ana-envelope", (await JsonAsync(await ana.GetAsync(Path, Ct))).GetProperty("blob").GetString());
        Assert.Equal("bob-envelope", (await JsonAsync(await bob.GetAsync(Path, Ct))).GetProperty("blob").GetString());
    }

    [Fact]
    public async Task The_session_cookie_is_rejected()
    {
        using var factory = new TestHostFactory();
        var (session, bearer) = await ClientsAsync(factory, "ana@example.com");
        await PutAsync(bearer, 0, "ana-envelope");

        Assert.Equal(HttpStatusCode.Unauthorized, (await session.GetAsync(Path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PutAsync(session, 1, "from-browser")).StatusCode);
        Assert.Equal("ana-envelope", (await JsonAsync(await bearer.GetAsync(Path, Ct))).GetProperty("blob").GetString());
    }

    [Fact]
    public async Task Anonymous_requests_are_rejected()
    {
        using var factory = new TestHostFactory();
        var anonymous = factory.CreateHttpsClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PutAsync(anonymous, 0, "x")).StatusCode);
    }
}
