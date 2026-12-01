using System.Net;
using System.Text;
using Maiordomus.Agent.Infrastructure.Updates;
using Microsoft.Extensions.Time.Testing;

namespace Maiordomus.Agent.Tests.Infrastructure.Updates;

public sealed class AgentUpdateCheckerTests : IDisposable
{
    private const string ServerUrl = "https://maiordomus.example.com";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maiordomus-agent-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly Handler _handler = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string CachePath => Path.Combine(_dir, AgentUpdateChecker.CacheFileName);

    public void Dispose()
    {
        _handler.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private AgentUpdateChecker Checker(string serverUrl = ServerUrl, string current = "0.4.1") =>
        new(new HttpClient(_handler, disposeHandler: false), serverUrl, CachePath, _time, current);

    private static HttpResponseMessage Manifest(string version) => Json($$"""{"version":"{{version}}","file":"maiordomus-agent-{{version}}-win-x64.zip","sha256":"00","size":1,"date":"2026-12-01T00:00:00Z"}""");

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Reads_the_published_version_anonymously_and_reports_a_newer_one()
    {
        _handler.Respond(() => Manifest("0.4.2"));

        var result = await Checker().CheckAsync(force: false, Ct);

        Assert.Equal("0.4.1", result.CurrentVersion);
        Assert.Equal("0.4.2", result.LatestVersion);
        Assert.True(result.UpdateAvailable);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal(new Uri("https://maiordomus.example.com/downloads/agent.json"), request.RequestUri);
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task Asks_the_server_at_most_once_every_24_hours()
    {
        _handler.Respond(() => Manifest("0.4.2"));
        await Checker().CheckAsync(force: false, Ct);

        _time.Advance(TimeSpan.FromHours(23));
        _handler.Respond(() => Manifest("0.4.3"));
        var cached = await Checker().CheckAsync(force: false, Ct);

        _time.Advance(TimeSpan.FromHours(1));
        var refreshed = await Checker().CheckAsync(force: false, Ct);

        Assert.Equal("0.4.2", cached.LatestVersion);
        Assert.True(cached.UpdateAvailable);
        Assert.Equal("0.4.3", refreshed.LatestVersion);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task A_forced_check_ignores_the_cache_and_refreshes_it()
    {
        _handler.Respond(() => Manifest("0.4.2"));
        await Checker().CheckAsync(force: false, Ct);
        _handler.Respond(() => Manifest("0.4.3"));

        var forced = await Checker().CheckAsync(force: true, Ct);
        var afterwards = await Checker().CheckAsync(force: false, Ct);

        Assert.Equal("0.4.3", forced.LatestVersion);
        Assert.Equal("0.4.3", afterwards.LatestVersion);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task The_cache_belongs_to_one_server_and_a_clock_set_back_invalidates_it()
    {
        _handler.Respond(() => Manifest("0.4.2"));
        await Checker().CheckAsync(force: false, Ct);

        await Checker(serverUrl: "https://other.example.com").CheckAsync(force: false, Ct);
        await Checker().CheckAsync(force: false, Ct);
        _time.AdjustTime(_time.GetUtcNow().AddDays(-2));
        await Checker().CheckAsync(force: false, Ct);

        Assert.Equal(4, _handler.Requests.Count);
    }

    [Fact]
    public async Task A_corrupt_cache_file_is_ignored()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(CachePath, "{ not json", Ct);
        _handler.Respond(() => Manifest("0.4.2"));

        var result = await Checker().CheckAsync(force: false, Ct);

        Assert.Equal("0.4.2", result.LatestVersion);
        Assert.Contains("0.4.2", await File.ReadAllTextAsync(CachePath, Ct));
    }

    [Fact]
    public async Task Up_to_date_or_older_published_versions_are_not_an_update()
    {
        _handler.Respond(() => Manifest("0.4.1"));
        var same = await Checker().CheckAsync(force: true, Ct);
        _handler.Respond(() => Manifest("0.3.0"));
        var older = await Checker().CheckAsync(force: true, Ct);

        Assert.False(same.UpdateAvailable);
        Assert.False(older.UpdateAvailable);
    }

    public static TheoryData<string> Failures => new()
    {
        "network",
        "timeout",
        "500",
        "404",
        "html",
        "no-version",
        "numeric-version",
        "garbage-version",
        "too-large",
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Any_failure_means_no_notice_and_never_throws(string failure)
    {
        _handler.Respond(failure switch
        {
            "network" => () => throw new HttpRequestException("down"),
            "timeout" => () => throw new TaskCanceledException("timeout"),
            "500" => () => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            "404" => () => new HttpResponseMessage(HttpStatusCode.NotFound),
            "html" => () => Json("<html>"),
            "no-version" => () => Json("""{"file":"x.zip"}"""),
            "numeric-version" => () => Json("""{"version":42}"""),
            "garbage-version" => () => Json("""{"version":"latest"}"""),
            _ => () => Json($$"""{"version":"9.9.9","pad":"{{new string('x', AgentUpdateChecker.MaxManifestBytes)}}"}"""),
        });

        var result = await Checker().CheckAsync(force: false, Ct);

        Assert.Null(result.LatestVersion);
        Assert.False(result.UpdateAvailable);
    }

    [Fact]
    public async Task A_failed_check_is_retried_after_an_hour_so_an_unreachable_server_never_slows_commands()
    {
        _handler.Respond(() => throw new HttpRequestException("down"));
        await Checker().CheckAsync(force: false, Ct);
        _handler.Respond(() => Manifest("0.4.2"));

        _time.Advance(TimeSpan.FromMinutes(59));
        var cached = await Checker().CheckAsync(force: false, Ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        var refreshed = await Checker().CheckAsync(force: false, Ct);

        Assert.False(cached.UpdateAvailable);
        Assert.True(refreshed.UpdateAvailable);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task A_cancelled_check_is_silent()
    {
        _handler.Respond(() => Manifest("0.4.2"));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var result = await Checker().CheckAsync(force: true, cancelled.Token);

        Assert.Null(result.LatestVersion);
    }

    [Fact]
    public async Task A_server_that_stalls_after_the_headers_gives_no_notice_once_the_timeout_passes()
    {
        var body = new StallingStream();
        _handler.Respond(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });

        var check = Checker().CheckAsync(force: false, Ct);
        await body.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(check.IsCompleted);
        _time.Advance(AgentUpdateChecker.Timeout);
        var result = await check.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Null(result.LatestVersion);
        Assert.False(result.UpdateAvailable);
    }

    [Fact]
    public void The_client_gives_up_after_3_seconds()
    {
        using var http = AgentUpdateChecker.CreateHttpClient();

        Assert.Equal(TimeSpan.FromSeconds(3), http.Timeout);
    }

    /// <summary>A body that never sends a byte: every read waits until it is cancelled.</summary>
    private sealed class StallingStream : MemoryStream
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class Handler : HttpMessageHandler
    {
        private Func<HttpResponseMessage> _respond = () => new HttpResponseMessage(HttpStatusCode.NotFound);

        public List<HttpRequestMessage> Requests { get; } = [];

        public void Respond(Func<HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_respond());
        }
    }
}
