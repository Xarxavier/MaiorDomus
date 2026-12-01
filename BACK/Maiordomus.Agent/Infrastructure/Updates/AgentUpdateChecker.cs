using System.Text.Json;
using Maiordomus.Agent.Application.Updates;
using Maiordomus.Agent.Infrastructure.Connection;

namespace Maiordomus.Agent.Infrastructure.Updates;

/// <summary>
/// Reads <c>&lt;serverUrl&gt;/downloads/agent.json</c> (anonymous, no token sent) and compares its <c>version</c> with
/// the running one. The answer is cached in <see cref="CacheFileName"/> next to the config, apart from the token, and
/// the server is asked at most once every <see cref="CheckInterval"/> unless the check is forced. A failed check is
/// cached for <see cref="FailureRetryInterval"/>, so an unreachable server never slows every command down but is asked
/// again soon. The whole request, body included, is bounded by <see cref="Timeout"/>. Nothing here throws.
/// </summary>
internal sealed class AgentUpdateChecker(HttpClient http, string serverUrl, string cachePath, TimeProvider time, string currentVersion) : IUpdateChecker
{
    public const string CacheFileName = "update-check.json";

    /// <summary>The manifest is a tiny JSON object; anything bigger is not one.</summary>
    public const int MaxManifestBytes = 16 * 1024;

    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    public static readonly TimeSpan FailureRetryInterval = TimeSpan.FromHours(1);

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>A client that gives up after <see cref="Timeout"/>; the check also bounds the body read itself.</summary>
    public static HttpClient CreateHttpClient() => new() { Timeout = Timeout };

    public async Task<UpdateCheckResult> CheckAsync(bool force, CancellationToken ct)
    {
        try
        {
            var now = time.GetUtcNow();
            if (!force && ReadCache() is { } cached && cached.ServerUrl == serverUrl
                && cached.CheckedAt <= now && now - cached.CheckedAt < (cached.LatestVersion is null ? FailureRetryInterval : CheckInterval))
            {
                return new UpdateCheckResult(currentVersion, cached.LatestVersion);
            }

            var latest = await FetchLatestAsync(ct);
            WriteCache(new CacheFile { ServerUrl = serverUrl, CheckedAt = now, LatestVersion = latest });
            return new UpdateCheckResult(currentVersion, latest);
        }
        catch (Exception)
        {
            // Includes cancellation: the caller notices its own token; an update check only ever stays silent.
            return new UpdateCheckResult(currentVersion, null);
        }
    }

    private async Task<string?> FetchLatestAsync(CancellationToken callerToken)
    {
        // HttpClient.Timeout stops at the headers (ResponseHeadersRead): this deadline covers the body too.
        using var deadline = new CancellationTokenSource(Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline.Token);
        var ct = linked.Token;
        try
        {
            using var response = await http.GetAsync(AgentEndpoints.AgentManifest(serverUrl), HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > MaxManifestBytes)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[MaxManifestBytes + 1];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0)
            {
                total += read;
            }

            if (total > MaxManifestBytes)
            {
                return null;
            }

            using var manifest = JsonDocument.Parse(buffer.AsMemory(0, total));
            return manifest.RootElement.ValueKind == JsonValueKind.Object
                && manifest.RootElement.TryGetProperty("version", out var version)
                && version.ValueKind == JsonValueKind.String
                && SemanticVersion.Parse(version.GetString()) is not null
                    ? version.GetString()!.Trim()
                    : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            // A timeout surfaces as OperationCanceledException without ct being cancelled.
            return null;
        }
    }

    private CacheFile? ReadCache()
    {
        try
        {
            return File.Exists(cachePath) ? JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(cachePath), JsonOptions) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void WriteCache(CacheFile cache)
    {
        try
        {
            if (Path.GetDirectoryName(cachePath) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            var temp = cachePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(cache, JsonOptions));
            File.Move(temp, cachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without a cache the next command simply asks again.
        }
    }

    private sealed class CacheFile
    {
        public string? ServerUrl { get; set; }

        public DateTimeOffset CheckedAt { get; set; }

        public string? LatestVersion { get; set; }
    }
}
