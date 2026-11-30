using System.Net;
using System.Text;
using Maiordomus.Agent.Application;
using Maiordomus.Agent.Infrastructure.Connection;

namespace Maiordomus.Agent.Tests.Infrastructure.Connection;

public class AgentStateClientTests
{
    private static readonly Uri StateUri = new("https://maiordomus.example.com/api/agent/state");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(AgentStateProbe Probe, HttpRequestMessage? Request)> ProbeAsync(Func<HttpResponseMessage> respond)
    {
        var handler = new Handler(respond);
        using var http = new HttpClient(handler);
        var probe = await new AgentStateClient(http, StateUri, "mdt_secret").GetAsync(Ct);
        return (probe, handler.Last);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Asks_with_the_bearer_token_and_reads_awake_and_work()
    {
        var (awake, request) = await ProbeAsync(() => Json("""{"awake":true,"workEnabled":true}"""));
        var (workOff, _) = await ProbeAsync(() => Json("""{"awake":true,"workEnabled":false}"""));
        var (asleep, _) = await ProbeAsync(() => Json("""{"awake":false,"workEnabled":false}"""));

        Assert.Equal(HttpMethod.Get, request!.Method);
        Assert.Equal(StateUri, request.RequestUri);
        Assert.Equal("Bearer mdt_secret", request.Headers.Authorization!.ToString());
        Assert.True(request.Headers.ConnectionClose);
        Assert.Equal(new AgentStateProbe(AgentStateStatus.Awake, true), awake);
        Assert.Equal(new AgentStateProbe(AgentStateStatus.Awake, false), workOff);
        Assert.Equal(new AgentStateProbe(AgentStateStatus.Asleep), asleep);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_rejected_token_is_reported_not_thrown(HttpStatusCode status)
    {
        var (probe, _) = await ProbeAsync(() => new HttpResponseMessage(status));

        Assert.Equal(AgentStateStatus.Rejected, probe.Status);
    }

    [Fact]
    public async Task Server_errors_bad_bodies_and_network_failures_are_unreachable()
    {
        var (serverError, _) = await ProbeAsync(() => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var (notJson, _) = await ProbeAsync(() => Json("<html>"));
        var (noAwake, _) = await ProbeAsync(() => Json("""{"workEnabled":true}"""));
        var (network, _) = await ProbeAsync(() => throw new HttpRequestException("down"));

        Assert.All([serverError, notJson, noAwake, network], p => Assert.Equal(AgentStateStatus.Unreachable, p.Status));
    }

    [Fact]
    public async Task A_body_over_4_KB_is_not_read_and_counts_as_unreachable()
    {
        var padding = new string(' ', AgentStateClient.MaxBodyBytes);
        var (declared, _) = await ProbeAsync(() => Json("{\"awake\":true,\"workEnabled\":true}" + padding));
        var (streamed, _) = await ProbeAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("{\"awake\":true}" + padding))),
        });

        Assert.Equal(AgentStateStatus.Unreachable, declared.Status);
        Assert.Equal(AgentStateStatus.Unreachable, streamed.Status);
    }

    [Fact]
    public void The_polling_client_keeps_no_idle_connection_between_polls()
    {
        using var handler = AgentStateClient.CreateHandler();
        using var http = AgentStateClient.CreateHttpClient();

        Assert.True(handler.PooledConnectionIdleTimeout < DormantWaiter.PollInterval * (1 - DormantWaiter.Jitter));
        Assert.True(handler.PooledConnectionLifetime < DormantWaiter.PollInterval * (1 - DormantWaiter.Jitter));
        Assert.Equal(TimeSpan.FromSeconds(15), http.Timeout);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, "asleep", true)]
    [InlineData(HttpStatusCode.Conflict, "ASLEEP", true)]
    [InlineData(HttpStatusCode.Conflict, "awake", false)]
    [InlineData(HttpStatusCode.Conflict, null, false)]
    [InlineData(HttpStatusCode.Unauthorized, "asleep", false)]
    public void Only_a_409_with_the_asleep_state_header_means_asleep(HttpStatusCode status, string? state, bool asleep)
    {
        var headers = state is null
            ? new Dictionary<string, IEnumerable<string>>()
            : new Dictionary<string, IEnumerable<string>> { ["x-maiordomus-agent-state"] = [state] };

        Assert.Equal(asleep, WebSocketAgentConnection.IsAsleepRefusal(status, headers));
    }

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            return Task.FromResult(respond());
        }
    }
}
