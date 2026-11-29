using System.Text.RegularExpressions;

namespace Maiordomus.Host.Install;

/// <summary>
/// Renders the Windows agent installer (<c>install.ps1</c>, an embedded template) for this server.
/// The script is executed by users straight from the network (<c>irm ... | iex</c>), so every value
/// injected into it is first reduced to a plain URL and then quoted as a PowerShell literal: a bad
/// configuration value or a forged Host header must never become code on a user's machine.
/// </summary>
public static partial class InstallScript
{
    private const string ResourceName = "Maiordomus.Host.Install.install.ps1";
    private const string ServerUrlPlaceholder = "'{{SERVER_URL}}'";
    private const string RepositoryUrlPlaceholder = "'{{REPOSITORY_URL}}'";

    private static readonly Lazy<string> Template = new(LoadTemplate);

    /// <summary>
    /// The template with both URLs injected. <paramref name="serverUrl"/> must already be safe
    /// (<see cref="SafeUrl"/>); an unsafe or missing repository URL becomes empty, which makes the
    /// script skip the plugin step instead of adding an unexpected marketplace.
    /// </summary>
    public static string Render(string serverUrl, string? repositoryUrl) =>
        Template.Value
            .Replace(ServerUrlPlaceholder, SingleQuoted(serverUrl), StringComparison.Ordinal)
            .Replace(RepositoryUrlPlaceholder, SingleQuoted(SafeUrl(repositoryUrl, httpsOnly: true) ?? ""), StringComparison.Ordinal);

    /// <summary>
    /// The URL without a trailing slash when it is an absolute http(s) URL with no credentials, query
    /// or fragment and only URL-safe ASCII characters; otherwise null. The character whitelist means
    /// no quote, space, <c>$</c>, backtick or newline can ever reach the script.
    /// </summary>
    public static string? SafeUrl(string? value, bool httpsOnly)
    {
        if (string.IsNullOrWhiteSpace(value) || !SafeUrlCharacters().IsMatch(value)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var schemeAllowed = uri.Scheme == Uri.UriSchemeHttps || (!httpsOnly && uri.Scheme == Uri.UriSchemeHttp);
        if (!schemeAllowed || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            return null;
        }

        var normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return SafeUrlCharacters().IsMatch(normalized) ? normalized : null;
    }

    /// <summary>
    /// A PowerShell single-quoted literal: nothing inside it is expanded, and each quote character
    /// (PowerShell also accepts the typographic single quotes) is escaped by doubling it.
    /// </summary>
    public static string SingleQuoted(string value)
    {
        var escaped = SingleQuoteCharacters().Replace(value, match => match.Value + match.Value);
        return $"'{escaped}'";
    }

    private static string LoadTemplate()
    {
        using var stream = typeof(InstallScript).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        using var reader = new StreamReader(stream);
        var template = reader.ReadToEnd();
        if (!template.Contains(ServerUrlPlaceholder, StringComparison.Ordinal)
            || !template.Contains(RepositoryUrlPlaceholder, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{ResourceName} lacks its URL placeholders.");
        }

        return template;
    }

    [GeneratedRegex(@"^[A-Za-z0-9:/._~%\-\[\]]+$")]
    private static partial Regex SafeUrlCharacters();

    [GeneratedRegex("['‘’‚‛]")]
    private static partial Regex SingleQuoteCharacters();
}
