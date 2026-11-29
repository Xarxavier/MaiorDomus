using System.Net;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.StaticSite;

namespace Maiordomus.Application.Tests.Host;

public class StaticSiteTests
{
    [Theory]
    [InlineData("/_astro/index.abc123.js", "public, max-age=31536000, immutable")]
    [InlineData("/index.html", "no-cache")]
    [InlineData("/favicon.svg", "public, max-age=3600")]
    [InlineData(null, "no-cache")]
    public void Chooses_cache_headers_by_path(string? path, string expected)
    {
        Assert.Equal(expected, StaticSiteExtensions.CacheControlFor(path));
    }

    [Fact]
    public async Task Unknown_api_routes_are_a_bare_404()
    {
        using var factory = new TestHostFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/api/does-not-exist", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
