using System.Net;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Install;

namespace Maiordomus.Application.Tests.Features.Install;

public class InstallScriptEndpointTests
{
    private static async Task<(HttpResponseMessage Response, string Body)> GetScriptAsync(Dictionary<string, string?>? settings = null)
    {
        using var factory = new TestHostFactory();
        foreach (var (key, value) in settings ?? [])
        {
            factory.Settings[key] = value;
        }

        var client = factory.CreateClient();
        var response = await client.GetAsync("/install.ps1", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response, body);
    }

    [Fact]
    public async Task Keeps_the_user_path_an_array_at_every_call_site()
    {
        // A one-entry PATH (the Windows default) is unrolled to a plain string by PowerShell unless the
        // call is wrapped in @(): the installer then glued paths without ';' and uninstall threw on .Count.
        var (_, body) = await GetScriptAsync();

        Assert.DoesNotMatch(@"\$entries\s*=\s*Get-UserPathEntries", body);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(body, @"\$entries\s*=\s*@\(Get-UserPathEntries\)").Count);
    }

    [Fact]
    public async Task Serves_the_script_as_uncached_utf8_text()
    {
        var (response, body) = await GetScriptAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        Assert.Contains("param(", body);
        Assert.DoesNotContain("'{{SERVER_URL}}'", body);
        Assert.DoesNotContain("'{{REPOSITORY_URL}}'", body);
    }

    [Fact]
    public async Task Injects_the_configured_public_base_url()
    {
        var (_, body) = await GetScriptAsync(new() { ["App:PublicBaseUrl"] = "https://maiordomus.example.com/" });

        Assert.Contains("$ServerUrl = 'https://maiordomus.example.com'", body);
    }

    [Fact]
    public async Task Falls_back_to_the_request_origin_without_a_configured_url()
    {
        var (_, body) = await GetScriptAsync();

        Assert.Contains("$ServerUrl = 'http://localhost'", body);
    }

    [Theory]
    [InlineData("https://evil.example.com/'; Remove-Item -Recurse ~; '")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://maiordomus.example.com")]
    [InlineData("https://user:pass@example.com")]
    [InlineData("https://maiordomus.example.com/?q=1")]
    [InlineData("not a url")]
    public async Task Ignores_an_unsafe_public_base_url(string configured)
    {
        var (response, body) = await GetScriptAsync(new() { ["App:PublicBaseUrl"] = configured });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("$ServerUrl = 'http://localhost'", body);
        Assert.DoesNotContain("Remove-Item -Recurse ~", body);
        Assert.DoesNotContain("evil.example.com", body);
    }

    [Fact]
    public async Task Injects_the_configured_repository_url()
    {
        var (_, body) = await GetScriptAsync(new() { ["App:RepositoryUrl"] = "https://github.com/OWNER/REPO.git" });

        Assert.Contains("$RepositoryUrl = 'https://github.com/OWNER/REPO.git'", body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://github.com/OWNER/REPO.git")]
    [InlineData("https://github.com/OWNER/REPO.git'; calc; '")]
    public async Task Leaves_the_repository_url_empty_when_unset_or_unsafe(string? configured)
    {
        var (_, body) = await GetScriptAsync(new() { ["App:RepositoryUrl"] = configured });

        Assert.Contains("$RepositoryUrl = ''", body);
        Assert.DoesNotContain("calc", body);
    }

    [Theory]
    [InlineData("abc", "'abc'")]
    [InlineData("a'b", "'a''b'")]
    // PowerShell also closes single-quoted strings on the typographic single quotes.
    [InlineData("a’b", "'a’’b'")]
    public void Quotes_values_as_powershell_literals(string value, string expected)
    {
        Assert.Equal(expected, InstallScript.SingleQuoted(value));
    }

    [Theory]
    [InlineData("https://maiordomus.example.com", true, "https://maiordomus.example.com")]
    [InlineData("https://maiordomus.example.com:8443/base/", true, "https://maiordomus.example.com:8443/base")]
    [InlineData("http://localhost:5180", false, "http://localhost:5180")]
    [InlineData("http://localhost:5180", true, null)]
    [InlineData("https://maiordomus.example.com/#frag", false, null)]
    [InlineData("  ", false, null)]
    [InlineData(null, false, null)]
    public void Normalizes_only_safe_urls(string? value, bool httpsOnly, string? expected)
    {
        Assert.Equal(expected, InstallScript.SafeUrl(value, httpsOnly));
    }
}
