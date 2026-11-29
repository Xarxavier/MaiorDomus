namespace Maiordomus.Application.Common.Options;

/// <summary>General settings, bound from the <c>App</c> configuration section.</summary>
public sealed class AppOptions
{
    public const string Section = "App";

    /// <summary>Public URL of the site (<c>APP_PUBLIC_BASE_URL</c>), for links in emails and chat replies.</summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>
    /// Git URL of the repository whose marketplace ships the Claude Code plugin (<c>APP_REPOSITORY_URL</c>).
    /// Optional: a self-hosted fork points it at its own copy; without it the agent installer skips the plugin.
    /// </summary>
    public string? RepositoryUrl { get; set; }
}
