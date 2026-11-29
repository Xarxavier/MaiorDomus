namespace Maiordomus.Application.Common.Options;

/// <summary>General settings, bound from the <c>App</c> configuration section.</summary>
public sealed class AppOptions
{
    public const string Section = "App";

    /// <summary>Public URL of the site (<c>APP_PUBLIC_BASE_URL</c>), for links in emails and chat replies.</summary>
    public string? PublicBaseUrl { get; set; }
}
