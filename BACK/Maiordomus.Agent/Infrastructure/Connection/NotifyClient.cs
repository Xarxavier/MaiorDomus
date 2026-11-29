using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Maiordomus.Agent.Infrastructure.Connection;

public enum NotifyOutcome
{
    Delivered,

    /// <summary>The server accepted it but the user has no linked chat.</summary>
    NoChat,
    RateLimited,

    /// <summary>Bad token, or the server refused the text.</summary>
    Rejected,
    InvalidText,
    Unreachable,
}

/// <summary>
/// <c>maiordomus-agent notify "&lt;text&gt;"</c>: posts a short text to <c>/api/notify</c> with the agent's
/// token, so any local tool (a build script, a terminal) can ping the user's chat.
/// </summary>
internal static class NotifyClient
{
    /// <summary>Same limit as the server; checked here so a script learns it without a round trip.</summary>
    public const int MaxTextLength = 1000;

    public static async Task<NotifyOutcome> SendAsync(string serverUrl, string token, string text, HttpMessageHandler? handler, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Length > MaxTextLength)
        {
            return NotifyOutcome.InvalidText;
        }

        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(30);
        using var request = new HttpRequestMessage(HttpMethod.Post, AgentEndpoints.Notify(serverUrl))
        {
            Content = JsonContent.Create(new { text = text.Trim() }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return NotifyOutcome.RateLimited;
            }

            if (!response.IsSuccessStatusCode)
            {
                return NotifyOutcome.Rejected;
            }

            // Business errors come back as 200 with an msn envelope instead of "delivered".
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return body.RootElement.TryGetProperty("delivered", out var delivered) && delivered.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? delivered.GetBoolean() ? NotifyOutcome.Delivered : NotifyOutcome.NoChat
                : NotifyOutcome.Rejected;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return NotifyOutcome.Unreachable;
        }
    }
}
