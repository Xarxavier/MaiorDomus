using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Maiordomus.Agent.Application;

namespace Maiordomus.Agent.Infrastructure.Connection;

/// <summary>
/// <c>GET /api/agent/state</c> with the personal access token, on one shared <see cref="HttpClient"/>: the only
/// request a sleeping agent makes. Every request closes its connection (and <see cref="CreateHttpClient"/> drops
/// idle ones after a second), so nothing stays open between polls. The body is read up to <see cref="MaxBodyBytes"/>.
/// Any failure is reported as a status, never thrown, so the dormant loop simply asks again later.
/// </summary>
internal sealed class AgentStateClient(HttpClient http, Uri stateUri, string token) : IAgentStateSource
{
    /// <summary>The answer is a tiny JSON object; anything bigger is not a real answer.</summary>
    public const int MaxBodyBytes = 4096;

    /// <summary>The client the agent polls with: short timeout, no connection kept idle between polls.</summary>
    public static HttpClient CreateHttpClient() => new(CreateHandler()) { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>Idle connections are dropped after a second, far below the 30 s between polls.</summary>
    public static SocketsHttpHandler CreateHandler() =>
        new() { PooledConnectionIdleTimeout = TimeSpan.FromSeconds(1), PooledConnectionLifetime = TimeSpan.FromSeconds(10) };

    public async Task<AgentStateProbe> GetAsync(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, stateUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.ConnectionClose = true;
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new AgentStateProbe(AgentStateStatus.Rejected);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new AgentStateProbe(AgentStateStatus.Unreachable);
            }

            if (await ReadBoundedAsync(response.Content, ct) is not { } bytes)
            {
                return new AgentStateProbe(AgentStateStatus.Unreachable);
            }

            using var body = JsonDocument.Parse(bytes);
            var root = body.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("awake", out var awake) || awake.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return new AgentStateProbe(AgentStateStatus.Unreachable);
            }

            var work = root.TryGetProperty("workEnabled", out var enabled) && enabled.ValueKind == JsonValueKind.True;
            return awake.GetBoolean() ? new AgentStateProbe(AgentStateStatus.Awake, work) : new AgentStateProbe(AgentStateStatus.Asleep);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            // A timeout surfaces as OperationCanceledException without ct being cancelled.
            return new AgentStateProbe(AgentStateStatus.Unreachable);
        }
    }

    /// <summary>The whole body, or null when it is longer than <see cref="MaxBodyBytes"/>.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > MaxBodyBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxBodyBytes + 1];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0)
        {
            total += read;
        }

        return total > MaxBodyBytes ? null : buffer[..total];
    }
}
