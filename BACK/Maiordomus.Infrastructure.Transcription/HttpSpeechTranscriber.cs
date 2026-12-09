using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Exceptions;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Transcription;

/// <summary>
/// The transcription service shipped in <c>infra/transcription</c>, reached over HTTP on the same host:
/// <c>POST {base}transcribe[?language=xx]</c> with the raw audio as the body answers
/// <c>{"text": "...", "durationSeconds": 12.3}</c>. The whole call is bounded by <see cref="TranscriptionOptions.Timeout"/>,
/// which the service also gets (<see cref="TimeoutHeader"/>) so it skips work nobody waits for any more. With a
/// <see cref="TranscriptionOptions.Token"/> every request carries it in <see cref="TokenHeader"/>. Answers larger than
/// <see cref="MaxResponseBytes"/> or not JSON are refused. Only outcomes and status codes are logged, never the text nor the token.
/// </summary>
public sealed class HttpSpeechTranscriber(HttpClient http, TranscriptionOptions options, TimeProvider time, ILogger<HttpSpeechTranscriber> logger)
    : ISpeechTranscriber
{
    public const string Endpoint = "transcribe";
    public const string HealthEndpoint = "health";
    public const string TokenHeader = "X-Transcription-Token";

    /// <summary>Seconds the caller still waits; the service drops the request if it cannot start transcribing within them.</summary>
    public const string TimeoutHeader = "X-Transcription-Timeout-Seconds";

    /// <summary>A transcript of 5 minutes of speech is a few KB; anything larger is not the service's answer.</summary>
    public const int MaxResponseBytes = 64 * 1024;

    /// <summary>Bound of a health check (<see cref="CheckAsync"/>).</summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool Enabled => options.IsConfigured;

    public async Task<SpeechTranscription> TranscribeAsync(CancellationToken ct, Stream audio, string mediaType, string? language = null)
    {
        if (options.BaseUrl is not { } baseUrl)
        {
            return SpeechTranscription.Failure(ErrorCodes.TranscriptionDisabled);
        }

        var hint = language ?? options.Language;
        var url = new Uri(baseUrl, hint is null ? Endpoint : $"{Endpoint}?language={Uri.EscapeDataString(hint)}");
        using var timeout = new CancellationTokenSource(options.Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            using var content = new StreamContent(audio);
            content.Headers.ContentType = MediaTypeHeaderValue.TryParse(mediaType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
            using var request = Request(HttpMethod.Post, url);
            request.Content = content;
            request.Headers.Add(TimeoutHeader, ((int)options.Timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                logger.LogWarning("The transcription service answered {Status}.", status);
                // 5xx: down or overloaded. 401/403: the token does not match, a server-side setup problem, not the audio.
                return SpeechTranscription.Failure(status >= 500 || status is 401 or 403 ? ErrorCodes.TranscriptionUnavailable : ErrorCodes.TranscriptionFailed);
            }

            if (response.Content.Headers.ContentType?.MediaType is not "application/json")
            {
                logger.LogWarning("The transcription service answered something that is not JSON.");
                return SpeechTranscription.Failure(ErrorCodes.TranscriptionFailed);
            }

            if (await ReadBoundedAsync(response.Content, linked.Token) is not { } json)
            {
                logger.LogWarning("The transcription service answered more than {Max} bytes; ignored.", MaxResponseBytes);
                return SpeechTranscription.Failure(ErrorCodes.TranscriptionFailed);
            }

            var body = JsonSerializer.Deserialize<TranscriptionBody>(json, Json);
            if (body?.Text is not { } text)
            {
                logger.LogWarning("The transcription service answered without a text.");
                return SpeechTranscription.Failure(ErrorCodes.TranscriptionFailed);
            }

            return SpeechTranscription.Success(text.Trim(), body.DurationSeconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            logger.LogWarning("The transcription service did not answer within {Timeout}.", options.Timeout);
            return SpeechTranscription.Failure(ErrorCodes.TranscriptionTimeout);
        }
        catch (HttpRequestException ex)
        {
            // Not running, refusing connections, or dropping them: the message only says how the connection failed.
            logger.LogWarning("The transcription service could not be reached: {Error}", ex.HttpRequestError);
            return SpeechTranscription.Failure(ErrorCodes.TranscriptionUnavailable);
        }
        catch (JsonException)
        {
            logger.LogWarning("The transcription service answered something that is not the expected JSON.");
            return SpeechTranscription.Failure(ErrorCodes.TranscriptionFailed);
        }
    }

    /// <summary>
    /// Whether the service answers its health check (<c>GET {base}health</c>) within <see cref="CheckTimeout"/>. Never
    /// throws, except when <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task<bool> CheckAsync(CancellationToken ct)
    {
        if (options.BaseUrl is not { } baseUrl)
        {
            return false;
        }

        using var timeout = new CancellationTokenSource(CheckTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            using var request = Request(HttpMethod.Get, new Uri(baseUrl, HealthEndpoint));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    private HttpRequestMessage Request(HttpMethod method, Uri url)
    {
        var request = new HttpRequestMessage(method, url);
        if (options.Token is { } token)
        {
            request.Headers.Add(TokenHeader, token);
        }

        return request;
    }

    /// <summary>The body, or null when it is (or says it is) larger than <see cref="MaxResponseBytes"/>.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength > MaxResponseBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxResponseBytes + 1];
        var read = 0;
        int last;
        while (read < buffer.Length && (last = await stream.ReadAsync(buffer.AsMemory(read), ct)) > 0)
        {
            read += last;
        }

        return read > MaxResponseBytes ? null : buffer[..read];
    }

    private sealed record TranscriptionBody(string? Text, double? DurationSeconds);
}

/// <summary>No transcription service configured: voice notes are answered with <c>msnTranscriptionDisabled</c>.</summary>
public sealed class DisabledSpeechTranscriber : ISpeechTranscriber
{
    public bool Enabled => false;

    public Task<SpeechTranscription> TranscribeAsync(CancellationToken ct, Stream audio, string mediaType, string? language = null) =>
        Task.FromResult(SpeechTranscription.Failure(ErrorCodes.TranscriptionDisabled));
}

/// <summary>The HTTP client behind <see cref="HttpSpeechTranscriber"/>; the call's bound is its own, not the client's.</summary>
public static class TranscriptionHttp
{
    /// <summary>The service runs on the same host: a connection not made within this is a service that is down.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    public static HttpClient CreateClient() => new(CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// No proxy (the audio goes straight to the service), no redirects (an answer never sends the audio or the token
    /// anywhere else), no decompression, no cookies.
    /// </summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        ConnectTimeout = ConnectTimeout,
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
    };
}
