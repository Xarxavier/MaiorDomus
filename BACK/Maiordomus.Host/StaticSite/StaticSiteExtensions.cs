namespace Maiordomus.Host.StaticSite;

/// <summary>
/// Serves the built FRONT from wwwroot (CI copies FRONT/dist there). Astro builds with
/// build.format "file", so /login lives in login.html; /api/* is never touched.
/// </summary>
public static class StaticSiteExtensions
{
    private const string NotFoundPage = "404.html";

    public static WebApplication UseMaiordomusStaticSite(this WebApplication app)
    {
        var webRoot = app.Environment.WebRootFileProvider;

        // /login -> /login.html when that page exists.
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value;
            if (path is { Length: > 1 }
                && !IsApi(context.Request.Path)
                && !Path.HasExtension(path)
                && webRoot.GetFileInfo($"{path.TrimEnd('/')}.html").Exists)
            {
                context.Request.Path = $"{path.TrimEnd('/')}.html";
            }

            await next(context);
        });

        // Same provider everywhere, so the rewrite, the default file and the file served agree.
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = webRoot });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = webRoot,
            OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = CacheControlFor(file.Context.Request.Path.Value)
        });
        return app;
    }

    /// <summary>
    /// Each deploy replaces the previous build's /_astro files, so pages always revalidate (a cheap
    /// 304 when unchanged); /_astro files carry a content hash in their name and are kept a year.
    /// /downloads (the packaged agent) always revalidates: the zip name only carries the version,
    /// so a rebuild of the same version replaces its bytes, and a cached copy would then fail the
    /// installer's SHA-256 check against the fresh agent.json.
    /// </summary>
    public static string CacheControlFor(string? path)
    {
        if (path is not null && path.StartsWith("/_astro/", StringComparison.Ordinal))
        {
            return "public, max-age=31536000, immutable";
        }

        if (path is not null && path.StartsWith("/downloads/", StringComparison.Ordinal))
        {
            return "no-cache";
        }

        return path is null || path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
            ? "no-cache"
            : "public, max-age=3600";
    }

    /// <summary>Unknown pages get the site's 404 page; unknown API routes stay a bare 404.</summary>
    public static WebApplication MapMaiordomusSiteFallback(this WebApplication app)
    {
        var notFound = app.Environment.WebRootFileProvider.GetFileInfo(NotFoundPage);

        app.MapFallback(async context =>
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            if (IsApi(context.Request.Path) || !notFound.Exists)
            {
                return;
            }

            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = CacheControlFor($"/{NotFoundPage}");
            await context.Response.SendFileAsync(notFound, context.RequestAborted);
        });

        return app;
    }

    private static bool IsApi(PathString path) => path.StartsWithSegments("/api");
}
