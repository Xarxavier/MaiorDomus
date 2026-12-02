using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Maiordomus.Agent.Infrastructure.Connection;

namespace Maiordomus.Agent.Infrastructure.Vault;

/// <summary>The encrypted vault as the server stores it.</summary>
internal sealed record RemoteVault(int Revision, string Blob);

/// <summary>The server side of the vault: an opaque blob with a revision.</summary>
internal interface IVaultRemote
{
    /// <summary>The stored vault, or null when the user has none yet. Throws <see cref="VaultException"/> when the server cannot answer.</summary>
    Task<RemoteVault?> GetAsync(CancellationToken ct);

    /// <summary>The new revision, or null when another machine wrote first (the caller re-reads and retries).</summary>
    Task<int?> PutAsync(int expectedRevision, string blob, CancellationToken ct);
}

/// <summary><c>GET</c>/<c>PUT /api/agent/vault</c> with the personal access token.</summary>
internal sealed class HttpVaultRemote(HttpClient http, string serverUrl, string token) : IVaultRemote
{
    /// <summary>The server caps the blob at 64 KB; anything much bigger is not a vault answer.</summary>
    public const int MaxResponseBytes = 256 * 1024;

    /// <summary>Redirects are not followed: the token and the vault go only to the configured server.</summary>
    public static HttpClient CreateHttpClient(HttpMessageHandler? handler = null)
    {
        var http = handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
            : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(30);
        http.MaxResponseContentBufferSize = MaxResponseBytes;
        return http;
    }

    public async Task<RemoteVault?> GetAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AgentEndpoints.Vault(serverUrl));
        using var response = await SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await ReadJsonAsync(response, ct);
        return body.TryGetProperty("revision", out var revision) && revision.ValueKind == JsonValueKind.Number
            && body.TryGetProperty("blob", out var blob) && blob.ValueKind == JsonValueKind.String
                ? new RemoteVault(Revision(revision), blob.GetString()!)
                : throw ServerError(body);
    }

    public async Task<int?> PutAsync(int expectedRevision, string blob, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, AgentEndpoints.Vault(serverUrl))
        {
            Content = JsonContent.Create(new { expectedRevision, blob }),
        };
        using var response = await SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return null;
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // A server older than the vault (the agent was updated first).
            throw new VaultException("This Maiordomus server does not support the vault yet. Try again after the server is updated.");
        }

        var body = await ReadJsonAsync(response, ct);
        return body.TryGetProperty("revision", out var revision) && revision.ValueKind == JsonValueKind.Number
            ? Revision(revision)
            : throw ServerError(body);
    }

    /// <summary>A revision is a positive 32-bit integer; anything else (a fraction, a huge number) is not a vault answer.</summary>
    private static int Revision(JsonElement revision) =>
        revision.TryGetInt32(out var value) && value >= 1
            ? value
            : throw new VaultException("The server sent an invalid vault revision.");

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new VaultException("The server could not be reached to read or save the vault.");
        }

        if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
        {
            response.Dispose();
            throw new VaultException("The vault is larger than the server accepts (64 KB). Remove accounts you no longer need.");
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            response.Dispose();
            throw new VaultException("Too many vault changes this hour; try again later.");
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            response.Dispose();
            throw new VaultException("The server refused the token. Check it with: maiordomus-agent doctor");
        }

        if ((int)response.StatusCode is >= 300 and < 400)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new VaultException($"The server answered {status} (a redirect) to the vault request; redirects are not followed. Check serverUrl.");
        }

        if (!response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Conflict))
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new VaultException($"The server answered {status} to the vault request.");
        }

        return response;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : throw new VaultException("The server sent an unexpected vault answer.");
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException)
        {
            throw new VaultException("The server sent an unexpected vault answer.");
        }
    }

    /// <summary>Business errors come back as 200 with an <c>msn</c> code in <c>message</c>.</summary>
    private static VaultException ServerError(JsonElement body) =>
        (body.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String ? message.GetString() : null) switch
        {
            "msnVaultBlobTooLarge" => new VaultException("The vault is larger than the server accepts (64 KB). Remove accounts you no longer need."),
            { } code => new VaultException($"The server refused the vault request ({code})."),
            null => new VaultException("The server sent an unexpected vault answer."),
        };
}
