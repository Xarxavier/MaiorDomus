using Maiordomus.Agent.Infrastructure.Connection;

namespace Maiordomus.Agent.Tests.Infrastructure.Connection;

public class AgentEndpointsTests
{
    [Theory]
    [InlineData("https://maiordomus.example.com", "wss://maiordomus.example.com/api/agent/ws")]
    [InlineData("https://maiordomus.example.com/", "wss://maiordomus.example.com/api/agent/ws")]
    [InlineData("http://localhost:5180", "ws://localhost:5180/api/agent/ws")]
    [InlineData("https://maiordomus.example.com/base/", "wss://maiordomus.example.com/base/api/agent/ws")]
    public void WebSocket_uri_derives_scheme_from_server_url(string serverUrl, string expected)
    {
        Assert.Equal(new Uri(expected), AgentEndpoints.WebSocket(serverUrl));
    }

    [Fact]
    public void Mcp_and_health_uris_are_relative_to_the_server()
    {
        Assert.Equal(new Uri("https://maiordomus.example.com/api/mcp"), AgentEndpoints.Mcp("https://maiordomus.example.com/"));
        Assert.Equal(new Uri("https://maiordomus.example.com/health/live"), AgentEndpoints.HealthLive("https://maiordomus.example.com"));
    }

    [Theory]
    [InlineData("ftp://maiordomus.example.com")]
    [InlineData("maiordomus.example.com")]
    [InlineData("")]
    public void Non_http_server_urls_are_rejected(string serverUrl)
    {
        Assert.False(AgentEndpoints.IsValidServerUrl(serverUrl));
        Assert.Throws<ArgumentException>(() => AgentEndpoints.WebSocket(serverUrl));
    }

    [Theory]
    [InlineData("http://maiordomus.example.com")]
    [InlineData("http://0.0.0.0:5180")]
    [InlineData("http://localhost.example.com")]
    public void Plain_http_to_a_remote_host_is_rejected_because_the_token_would_travel_in_clear(string serverUrl)
    {
        Assert.False(AgentEndpoints.IsValidServerUrl(serverUrl));
        Assert.Contains("https", AgentEndpoints.ServerUrlProblem(serverUrl));
        Assert.Throws<ArgumentException>(() => AgentEndpoints.WebSocket(serverUrl));
        Assert.Throws<ArgumentException>(() => AgentEndpoints.Mcp(serverUrl));
    }

    [Theory]
    [InlineData("http://localhost:5180")]
    [InlineData("http://LOCALHOST:5180")]
    [InlineData("http://127.0.0.1:5180")]
    [InlineData("http://[::1]:5180")]
    [InlineData("https://maiordomus.example.com")]
    public void Https_or_plain_http_to_the_local_machine_is_accepted(string serverUrl)
    {
        Assert.True(AgentEndpoints.IsValidServerUrl(serverUrl));
        Assert.Null(AgentEndpoints.ServerUrlProblem(serverUrl));
    }
}
