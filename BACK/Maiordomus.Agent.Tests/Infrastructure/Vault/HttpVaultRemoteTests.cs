using System.Net;
using System.Text.Json;
using Maiordomus.Agent.Infrastructure.Vault;

namespace Maiordomus.Agent.Tests.Infrastructure.Vault;

public class HttpVaultRemoteTests
{
    private const string ServerUrl = "https://maiordomus.example.com/base";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (HttpVaultRemote Remote, StubHandler Handler) Remote(HttpStatusCode status, string body)
    {
        var handler = new StubHandler(status, body);
        return (new HttpVaultRemote(HttpVaultRemote.CreateHttpClient(handler), ServerUrl, "mdt_secret"), handler);
    }

    [Fact]
    public async Task Get_reads_revision_and_blob_with_the_bearer_token()
    {
        var (remote, handler) = Remote(HttpStatusCode.OK, """{"revision":3,"blob":"envelope"}""");

        var vault = await remote.GetAsync(Ct);

        Assert.Equal(new RemoteVault(3, "envelope"), vault);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://maiordomus.example.com/base/api/agent/vault", request.Uri);
        Assert.Equal("Bearer mdt_secret", request.Authorization);
    }

    [Fact]
    public async Task Get_404_means_no_vault()
    {
        var (remote, _) = Remote(HttpStatusCode.NotFound, """{"code":400,"message":"msnVaultNotFound"}""");

        Assert.Null(await remote.GetAsync(Ct));
    }

    [Fact]
    public async Task Put_sends_the_expected_revision_and_blob_and_returns_the_new_revision()
    {
        var (remote, handler) = Remote(HttpStatusCode.OK, """{"revision":4}""");

        Assert.Equal(4, await remote.PutAsync(3, "envelope", Ct));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        var body = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal(3, body.GetProperty("expectedRevision").GetInt32());
        Assert.Equal("envelope", body.GetProperty("blob").GetString());
    }

    [Fact]
    public async Task Put_409_is_a_conflict_not_an_error()
    {
        var (remote, _) = Remote(HttpStatusCode.Conflict, """{"code":400,"message":"msnVaultRevisionConflict"}""");

        Assert.Null(await remote.PutAsync(3, "envelope", Ct));
    }

    [Fact]
    public async Task An_oversized_vault_gets_an_actionable_message()
    {
        var (remote, _) = Remote(HttpStatusCode.OK, """{"code":400,"message":"msnVaultBlobTooLarge","msn":"msnBusinessException"}""");

        var error = await Assert.ThrowsAsync<VaultException>(() => remote.PutAsync(0, "envelope", Ct));

        Assert.Contains("64 KB", error.Message);
    }

    [Fact]
    public async Task A_413_from_the_size_limit_gets_the_same_actionable_message()
    {
        var (remote, _) = Remote(HttpStatusCode.RequestEntityTooLarge, """{"code":400,"message":"msnVaultBlobTooLarge"}""");

        var error = await Assert.ThrowsAsync<VaultException>(() => remote.PutAsync(0, "envelope", Ct));

        Assert.Contains("64 KB", error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "token")]
    [InlineData(HttpStatusCode.InternalServerError, "500")]
    public async Task Refusals_and_failures_are_vault_errors_without_the_token(HttpStatusCode status, string mentions)
    {
        var (remote, _) = Remote(status, "");

        var error = await Assert.ThrowsAsync<VaultException>(() => remote.GetAsync(Ct));

        Assert.Contains(mentions, error.Message);
        Assert.DoesNotContain("mdt_secret", error.Message);
    }

    [Fact]
    public async Task Put_404_means_a_server_without_the_vault()
    {
        var (remote, _) = Remote(HttpStatusCode.NotFound, "");

        var error = await Assert.ThrowsAsync<VaultException>(() => remote.PutAsync(0, "envelope", Ct));

        Assert.Contains("does not support the vault", error.Message);
    }

    [Fact]
    public async Task A_redirect_is_an_error_and_is_not_followed_with_the_token()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var requests = 0;
        var server = Task.Run(async () =>
        {
            while (!Ct.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(Ct);
                Interlocked.Increment(ref requests);
                await using var stream = client.GetStream();
                var buffer = new byte[4096];
                _ = await stream.ReadAsync(buffer, Ct);
                var response = $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{port}/elsewhere\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(response), Ct);
            }
        }, Ct);
        using var http = HttpVaultRemote.CreateHttpClient();
        var remote = new HttpVaultRemote(http, $"http://127.0.0.1:{port}", "mdt_secret");

        var error = await Assert.ThrowsAsync<VaultException>(() => remote.GetAsync(Ct));

        Assert.Contains("redirect", error.Message);
        Assert.Equal(1, Volatile.Read(ref requests));
        listener.Stop();
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri, string? Authorization, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(),
                request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}
