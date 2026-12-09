using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Maiordomus.Infrastructure.Transcription;

/// <summary>
/// Settings of the local transcription service from the <c>Transcription:*</c> keys (<c>TRANSCRIPTION_URL</c>,
/// <c>TRANSCRIPTION_LANGUAGE</c>, <c>TRANSCRIPTION_TIMEOUT_SECONDS</c>, <c>TRANSCRIPTION_TOKEN</c>,
/// <c>TRANSCRIPTION_ALLOW_REMOTE</c>). Read by hand rather than bound: appsettings.json ships every key empty, and empty
/// means "off" (URL) or "default" (the others), never a binding error. Audio is user content: the URL must be loopback
/// unless a remote service is allowed explicitly, and then a token is required.
/// </summary>
public sealed record TranscriptionOptions
{
    public const string UrlKey = "Transcription:Url";
    public const string LanguageKey = "Transcription:Language";
    public const string TimeoutKey = "Transcription:TimeoutSeconds";
    public const string TokenKey = "Transcription:Token";
    public const string AllowRemoteKey = "Transcription:AllowRemote";

    /// <summary>Shortest token accepted: a shared secret, e.g. <c>openssl rand -hex 32</c>.</summary>
    public const int MinTokenLength = 32;

    /// <summary>
    /// The whole call (upload, the service's queue and the transcription itself). A 5-minute voice note with the
    /// <c>small</c> model on a few CPU threads takes well under that.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Base URL of the service, e.g. <c>http://127.0.0.1:5190/</c>; null turns voice notes off.</summary>
    public Uri? BaseUrl { get; init; }

    /// <summary>ISO 639-1 hint sent with every request; null lets the service use its own default.</summary>
    public string? Language { get; init; }

    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>Shared secret sent to the service in <c>X-Transcription-Token</c>; null sends none. Never logged.</summary>
    public string? Token { get; init; }

    public bool IsConfigured => BaseUrl is not null;

    public static TranscriptionOptions FromConfiguration(IConfiguration configuration)
    {
        var url = Read(configuration, UrlKey);
        var language = Read(configuration, LanguageKey)?.ToLowerInvariant();
        var timeout = Read(configuration, TimeoutKey);
        var token = Read(configuration, TokenKey);
        var allowRemote = Read(configuration, AllowRemoteKey) switch
        {
            null => false,
            var raw when bool.TryParse(raw, out var allowed) => allowed,
            var raw => throw new InvalidOperationException($"TRANSCRIPTION_ALLOW_REMOTE must be true or false, but was '{raw}'."),
        };

        Uri? baseUrl = null;
        if (url is not null)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException("TRANSCRIPTION_URL must be an absolute http(s) URL.");
            }

            if (!parsed.IsLoopback && !allowRemote)
            {
                throw new InvalidOperationException(
                    "TRANSCRIPTION_URL must point at this host (127.0.0.1, localhost or [::1]): voice notes are user content. "
                    + "Set TRANSCRIPTION_ALLOW_REMOTE=true, with a TRANSCRIPTION_TOKEN, only for a service you control on a private network.");
            }

            if (!parsed.IsLoopback && token is null)
            {
                throw new InvalidOperationException("A remote TRANSCRIPTION_URL needs a TRANSCRIPTION_TOKEN.");
            }

            if (!string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
            {
                throw new InvalidOperationException("TRANSCRIPTION_URL must be a plain base URL, without credentials, query or fragment.");
            }

            // A trailing slash keeps the base path when the endpoint is resolved against it.
            baseUrl = parsed.AbsoluteUri.EndsWith('/') ? parsed : new Uri(parsed.AbsoluteUri + "/");
        }

        if (language is not null && (language.Length is < 2 or > 3 || !language.All(char.IsAsciiLetterLower)))
        {
            throw new InvalidOperationException("TRANSCRIPTION_LANGUAGE must be an ISO 639-1 code such as 'es' or 'en'.");
        }

        if (token is not null && (token.Length < MinTokenLength || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~')))
        {
            // The value itself is never put in the message.
            throw new InvalidOperationException(
                $"TRANSCRIPTION_TOKEN must be at least {MinTokenLength} characters of letters, digits, '-', '_', '.' or '~' (e.g. openssl rand -hex 32).");
        }

        return new TranscriptionOptions
        {
            BaseUrl = baseUrl,
            Language = language,
            Timeout = timeout is null ? DefaultTimeout : ReadTimeout(timeout),
            Token = token,
        };
    }

    private static TimeSpan ReadTimeout(string raw) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 10 and <= 900
            ? TimeSpan.FromSeconds(seconds)
            : throw new InvalidOperationException($"TRANSCRIPTION_TIMEOUT_SECONDS must be a number between 10 and 900, but was '{raw}'.");

    private static string? Read(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
