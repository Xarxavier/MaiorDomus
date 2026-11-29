using System.Net;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Host;

public class HealthEndpointTests
{
    [Fact]
    public async Task Live_answers_ok_without_touching_the_database()
    {
        using var factory = new TestHostFactory { DatabaseReachable = false };
        var client = factory.CreateClient();

        var response = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Health_answers_ok_when_the_database_is_reachable()
    {
        using var factory = new TestHostFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/health", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Health_answers_503_when_the_database_is_unreachable()
    {
        using var factory = new TestHostFactory { DatabaseReachable = false };
        var client = factory.CreateClient();

        var response = await client.GetAsync("/health", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("database unreachable", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
