using System.Net;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.StaticSite;

namespace Maiordomus.Application.Tests.Features.Install;

/// <summary>/downloads holds the packaged agent CI copies into wwwroot; it is served as plain static files.</summary>
public sealed class AgentDownloadsTests : IDisposable
{
    private readonly string _webRoot = Path.Combine(Path.GetTempPath(), "maiordomus-tests-" + Guid.NewGuid().ToString("N"));

    public AgentDownloadsTests()
    {
        Directory.CreateDirectory(Path.Combine(_webRoot, "downloads"));
        File.WriteAllText(Path.Combine(_webRoot, "downloads", "agent.json"), """{"version":"0.1.0"}""");
        File.WriteAllBytes(Path.Combine(_webRoot, "downloads", "maiordomus-agent-0.1.0-win-x64.zip"), [0x50, 0x4B, 0x05, 0x06]);
    }

    public void Dispose() => Directory.Delete(_webRoot, recursive: true);

    [Theory]
    [InlineData("/downloads/agent.json", "application/json")]
    [InlineData("/downloads/maiordomus-agent-0.1.0-win-x64.zip", "application/x-zip-compressed")]
    public async Task Serves_the_manifest_and_the_zip_uncached(string path, string contentType)
    {
        using var factory = new TestHostFactory { WebRoot = _webRoot };
        var client = factory.CreateClient();

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
    }

    [Theory]
    [InlineData("/downloads/agent.json")]
    [InlineData("/downloads/maiordomus-agent-0.1.0-win-x64.zip")]
    public void Download_cache_headers_always_revalidate(string path)
    {
        Assert.Equal("no-cache", StaticSiteExtensions.CacheControlFor(path));
    }
}
