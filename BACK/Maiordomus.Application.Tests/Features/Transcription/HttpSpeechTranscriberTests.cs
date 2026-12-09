using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Exceptions;
using Maiordomus.Infrastructure.Transcription;
using Microsoft.Extensions.Configuration;
using Maiordomus.Application.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maiordomus.Application.Tests.Features.Transcription;

public class HttpSpeechTranscriberTests
{
    private static readonly Uri Service = new("http://127.0.0.1:5190/");
    private static readonly byte[] Audio = [0x4F, 0x67, 0x67, 0x53, 1, 2, 3];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Token = "0123456789abcdef0123456789abcdef";

    private static HttpSpeechTranscriber Transcriber(FakeHandler handler, TimeSpan? timeout = null, string? language = null, string? token = null,
        ILogger<HttpSpeechTranscriber>? logger = null) =>
        new(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            new TranscriptionOptions { BaseUrl = Service, Language = language, Timeout = timeout ?? TranscriptionOptions.DefaultTimeout, Token = token },
            TimeProvider.System, logger ?? NullLogger<HttpSpeechTranscriber>.Instance);

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Posts_the_raw_audio_and_returns_the_text_and_duration()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Json("""{"text":"  hola, anotá esto  ","durationSeconds":4.5}""")));

        var result = await Transcriber(handler, language: "es").TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg");

        Assert.True(result.Succeeded);
        Assert.Equal("hola, anotá esto", result.Text);
        Assert.Equal(4.5, result.DurationSeconds);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://127.0.0.1:5190/transcribe?language=es", request.Uri.AbsoluteUri);
        Assert.Equal("audio/ogg", request.ContentType);
        Assert.Equal(Audio, request.Body);
    }

    [Fact]
    public async Task The_language_of_the_call_wins_and_none_lets_the_service_choose()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Json("""{"text":"hi"}""")));
        var transcriber = Transcriber(handler);

        await transcriber.TranscribeAsync(Ct, new MemoryStream(Audio), "audio/mpeg");
        await transcriber.TranscribeAsync(Ct, new MemoryStream(Audio), "audio/mpeg", "en");

        Assert.Equal(["http://127.0.0.1:5190/transcribe", "http://127.0.0.1:5190/transcribe?language=en"],
            handler.Requests.Select(r => r.Uri.AbsoluteUri));
    }

    [Fact]
    public async Task An_empty_transcript_is_a_success_with_empty_text()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Json("""{"text":"   ","durationSeconds":2}""")));

        var result = await Transcriber(handler).TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg");

        Assert.True(result.Succeeded);
        Assert.Equal(string.Empty, result.Text);
    }

    [Fact]
    public async Task A_service_too_slow_fails_with_the_timeout_code()
    {
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Json("{}");
        });

        var result = await Transcriber(handler, timeout: TimeSpan.FromMilliseconds(100)).TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg")
            .WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(ErrorCodes.TranscriptionTimeout, result.ErrorCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, ErrorCodes.TranscriptionUnavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ErrorCodes.TranscriptionUnavailable)]
    [InlineData(HttpStatusCode.Unauthorized, ErrorCodes.TranscriptionUnavailable)]
    [InlineData(HttpStatusCode.Forbidden, ErrorCodes.TranscriptionUnavailable)]
    [InlineData(HttpStatusCode.UnsupportedMediaType, ErrorCodes.TranscriptionFailed)]
    [InlineData(HttpStatusCode.Found, ErrorCodes.TranscriptionFailed)]
    [InlineData(HttpStatusCode.BadRequest, ErrorCodes.TranscriptionFailed)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, ErrorCodes.TranscriptionFailed)]
    public async Task An_error_status_fails_with_its_code(HttpStatusCode status, string expected)
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Json("""{"error":"no"}""", status)));

        var result = await Transcriber(handler).TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg");

        Assert.False(result.Succeeded);
        Assert.Equal(expected, result.ErrorCode);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task A_service_that_cannot_be_reached_is_unavailable()
    {
        var handler = new FakeHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"));

        var result = await Transcriber(handler).TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg");

        Assert.Equal(ErrorCodes.TranscriptionUnavailable, result.ErrorCode);
    }

    [Theory]
    [InlineData("not json", "application/json")]
    [InlineData("""{"durationSeconds":3}""", "application/json")]
    [InlineData("<html></html>", "text/html")]
    public async Task An_unexpected_answer_fails(string body, string contentType)
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, contentType),
        }));

        var result = await Transcriber(handler).TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg");

        Assert.Equal(ErrorCodes.TranscriptionFailed, result.ErrorCode);
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_a_failure()
    {
        using var cancel = new CancellationTokenSource();
        var handler = new FakeHandler(async (_, ct) =>
        {
            await cancel.CancelAsync();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Json("{}");
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Transcriber(handler).TranscribeAsync(cancel.Token, new MemoryStream(Audio), "audio/ogg"));
    }

    [Fact]
    public async Task Without_a_url_the_feature_is_off()
    {
        var handler = new FakeHandler((_, _) => throw new InvalidOperationException("must not be called"));
        var transcriber = new HttpSpeechTranscriber(new HttpClient(handler), new TranscriptionOptions(), TimeProvider.System,
            NullLogger<HttpSpeechTranscriber>.Instance);
        ISpeechTranscriber disabled = new DisabledSpeechTranscriber();

        var result = await transcriber.TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg");
        var fromDisabled = await disabled.TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg");

        Assert.False(transcriber.Enabled);
        Assert.False(disabled.Enabled);
        Assert.Equal(ErrorCodes.TranscriptionDisabled, result.ErrorCode);
        Assert.Equal(ErrorCodes.TranscriptionDisabled, fromDisabled.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Empty_configuration_registers_the_disabled_transcriber()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TranscriptionOptions.UrlKey] = "",
            [TranscriptionOptions.LanguageKey] = "",
            [TranscriptionOptions.TimeoutKey] = "",
        }).Build();
        var services = new ServiceCollection().AddSingleton(TimeProvider.System).AddLogging();

        var transcriber = services.AddMaiordomusTranscription(configuration).BuildServiceProvider().GetRequiredService<ISpeechTranscriber>();

        Assert.IsType<DisabledSpeechTranscriber>(transcriber);
    }

    [Fact]
    public void A_configured_url_registers_the_http_transcriber_with_its_settings()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TranscriptionOptions.UrlKey] = "http://127.0.0.1:5190",
            [TranscriptionOptions.LanguageKey] = "EN",
            [TranscriptionOptions.TimeoutKey] = "90",
        }).Build();
        var provider = new ServiceCollection().AddSingleton(TimeProvider.System).AddLogging().AddMaiordomusTranscription(configuration).BuildServiceProvider();

        var transcriber = provider.GetRequiredService<ISpeechTranscriber>();
        var options = provider.GetRequiredService<TranscriptionOptions>();

        Assert.IsType<HttpSpeechTranscriber>(transcriber);
        Assert.True(transcriber.Enabled);
        Assert.Equal("http://127.0.0.1:5190/", options.BaseUrl!.AbsoluteUri);
        Assert.Equal("en", options.Language);
        Assert.Equal(TimeSpan.FromSeconds(90), options.Timeout);
    }

    [Theory]
    [InlineData(TranscriptionOptions.UrlKey, "not a url")]
    [InlineData(TranscriptionOptions.UrlKey, "ftp://127.0.0.1/")]
    [InlineData(TranscriptionOptions.UrlKey, "http://transcription.example.com/")]
    [InlineData(TranscriptionOptions.UrlKey, "http://[fd00::5]:5190/")]
    [InlineData(TranscriptionOptions.UrlKey, "http://user:pass@127.0.0.1:5190/")]
    [InlineData(TranscriptionOptions.UrlKey, "http://127.0.0.1:5190/?x=1")]
    [InlineData(TranscriptionOptions.TokenKey, "short")]
    [InlineData(TranscriptionOptions.TokenKey, "0123456789abcdef0123456789abcde f")]
    [InlineData(TranscriptionOptions.AllowRemoteKey, "maybe")]
    [InlineData(TranscriptionOptions.LanguageKey, "spanish")]
    [InlineData(TranscriptionOptions.TimeoutKey, "5")]
    [InlineData(TranscriptionOptions.TimeoutKey, "two minutes")]
    public void Invalid_settings_fail_at_startup(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TranscriptionOptions.UrlKey] = "http://127.0.0.1:5190",
            [key] = value,
        }).Build();

        Assert.Throws<InvalidOperationException>(() => TranscriptionOptions.FromConfiguration(configuration));
    }

    [Theory]
    [InlineData("http://127.0.0.1:5190")]
    [InlineData("http://localhost:5190")]
    [InlineData("http://[::1]:5190")]
    public void Loopback_urls_are_accepted(string url)
    {
        var options = TranscriptionOptions.FromConfiguration(Configuration(new() { [TranscriptionOptions.UrlKey] = url }));

        Assert.True(options.IsConfigured);
        Assert.Null(options.Token);
    }

    [Fact]
    public void A_remote_url_needs_both_the_explicit_opt_in_and_a_token()
    {
        Dictionary<string, string?> remote = new()
        {
            [TranscriptionOptions.UrlKey] = "https://transcription.example.com",
            [TranscriptionOptions.AllowRemoteKey] = "true",
        };

        Assert.Throws<InvalidOperationException>(() => TranscriptionOptions.FromConfiguration(Configuration(remote)));
        remote[TranscriptionOptions.TokenKey] = Token;
        var options = TranscriptionOptions.FromConfiguration(Configuration(remote));
        Assert.Equal("https://transcription.example.com/", options.BaseUrl!.AbsoluteUri);
        Assert.Equal(Token, options.Token);
    }

    [Fact]
    public void An_invalid_token_is_refused_without_showing_it()
    {
        var error = Assert.Throws<InvalidOperationException>(() => TranscriptionOptions.FromConfiguration(Configuration(new()
        {
            [TranscriptionOptions.UrlKey] = "http://127.0.0.1:5190",
            [TranscriptionOptions.TokenKey] = "secret-but-too-short",
        })));

        Assert.DoesNotContain("secret-but-too-short", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_token_and_the_callers_timeout_go_with_every_request_and_the_token_is_never_logged()
    {
        var logger = new RecordingLogger<HttpSpeechTranscriber>();
        var handler = new FakeHandler((_, _) => Task.FromResult(Json("""{"error":"no"}""", HttpStatusCode.Unauthorized)));

        await Transcriber(handler, timeout: TimeSpan.FromSeconds(90), token: Token, logger: logger).TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg");

        var request = Assert.Single(handler.Requests);
        Assert.Equal(Token, request.Headers[HttpSpeechTranscriber.TokenHeader]);
        Assert.Equal("90", request.Headers[HttpSpeechTranscriber.TimeoutHeader]);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_a_token_no_token_header_is_sent()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Json("""{"text":"hi"}""")));

        await Transcriber(handler).TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg");

        Assert.False(Assert.Single(handler.Requests).Headers.ContainsKey(HttpSpeechTranscriber.TokenHeader));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_over_the_size_cap_is_refused(bool declaresLength)
    {
        var json = Encoding.UTF8.GetBytes($$"""{"text":"{{new string('a', HttpSpeechTranscriber.MaxResponseBytes)}}"}""");
        var handler = new FakeHandler((_, _) =>
        {
            HttpContent content = declaresLength ? new ByteArrayContent(json) : new UnsizedContent(json);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

        var result = await Transcriber(handler).TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg");

        Assert.Equal(ErrorCodes.TranscriptionFailed, result.ErrorCode);
    }

    [Fact]
    public async Task An_answer_just_under_the_size_cap_is_read()
    {
        var text = new string('a', HttpSpeechTranscriber.MaxResponseBytes - 20);
        var handler = new FakeHandler((_, _) => Task.FromResult(Json($$"""{"text":"{{text}}"}""")));

        var result = await Transcriber(handler).TranscribeAsync(Ct, new MemoryStream(Audio), "audio/ogg");

        Assert.Equal(text, result.Text);
    }

    [Fact]
    public void The_client_follows_no_redirect_and_uses_no_proxy_nor_cookies()
    {
        using var handler = TranscriptionHttp.CreateHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
    }

    [Fact]
    public async Task The_health_check_says_whether_the_service_answers_and_sends_the_token()
    {
        var status = HttpStatusCode.OK;
        var handler = new FakeHandler((_, _) => Task.FromResult(Json("""{"status":"ok"}""", status)));
        var transcriber = Transcriber(handler, token: Token);

        var up = await transcriber.CheckAsync(Ct);
        status = HttpStatusCode.ServiceUnavailable;
        var down = await transcriber.CheckAsync(Ct);
        var unreachable = await Transcriber(new FakeHandler((_, _) => throw new HttpRequestException("refused"))).CheckAsync(Ct);

        Assert.True(up);
        Assert.False(down);
        Assert.False(unreachable);
        Assert.Equal("http://127.0.0.1:5190/health", handler.Requests[0].Uri.AbsoluteUri);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal(Token, handler.Requests[0].Headers[HttpSpeechTranscriber.TokenHeader]);
    }

    [Fact]
    public async Task The_probe_logs_only_when_the_availability_changes()
    {
        var up = true;
        var handler = new FakeHandler((_, _) => up
            ? Task.FromResult(Json("""{"status":"ok"}"""))
            : throw new HttpRequestException("refused"));
        var logger = new RecordingLogger<TranscriptionProbe>();
        var probe = new TranscriptionProbe(Transcriber(handler), TimeProvider.System, logger);

        await probe.ProbeAsync(Ct);
        await probe.ProbeAsync(Ct);
        up = false;
        await probe.ProbeAsync(Ct);
        await probe.ProbeAsync(Ct);
        up = true;
        await probe.ProbeAsync(Ct);

        Assert.Equal([LogLevel.Information, LogLevel.Warning, LogLevel.Information], logger.Entries.Select(e => e.Level));
        Assert.True(probe.Available);
    }

    [Fact]
    public void The_probe_runs_only_when_a_service_is_configured()
    {
        static IServiceCollection Services(string url) => new ServiceCollection().AddSingleton(TimeProvider.System).AddLogging()
            .AddMaiordomusTranscription(Configuration(new() { [TranscriptionOptions.UrlKey] = url }));

        Assert.Contains(Services("http://127.0.0.1:5190").BuildServiceProvider().GetServices<IHostedService>(), s => s is TranscriptionProbe);
        Assert.DoesNotContain(Services("").BuildServiceProvider().GetServices<IHostedService>(), s => s is TranscriptionProbe);
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    /// <summary>A body that does not say how long it is, as a chunked answer would.</summary>
    private sealed class UnsizedContent(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed record SeenRequest(HttpMethod Method, Uri Uri, string? ContentType, byte[] Body, Dictionary<string, string> Headers);

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<SeenRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Requests.Add(new SeenRequest(request.Method, request.RequestUri!, request.Content?.Headers.ContentType?.MediaType, body,
                request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value))));
            return await answer(request, cancellationToken);
        }
    }
}
