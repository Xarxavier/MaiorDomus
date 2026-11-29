using DbUp;
using DbUp.Engine;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;

/// <summary>
/// Applies the embedded <c>Migrations/*.sql</c> scripts. DbUp journals each applied script in
/// <c>public.schemaversions</c>, so running this on every startup is a no-op once the database is
/// current. Scripts are frozen once deployed: change the schema with a new script.
/// </summary>
public class DataBaseInitializer(string connectionString, ILogger<DataBaseInitializer> logger)
{
    // A migration that needs longer than this should be run by hand.
    private static readonly TimeSpan ScriptTimeout = TimeSpan.FromMinutes(20);

    /// <summary>
    /// DbUp orders scripts by name, which would run <c>0.0.10.sql</c> before <c>0.0.2.sql</c>. This orders
    /// them by the version in the file name instead. DbUp also matches names against the journal with
    /// it, so only identical names compare equal: journal entries keep their exact names and scripts
    /// already applied are never run again.
    /// </summary>
    public static IComparer<string> ScriptOrder { get; } = new VersionScriptNameComparer();

    // Virtual only so host tests can swap in a no-op.
    public virtual void Initialize()
    {
        // The database itself must already exist. Variables are disabled because DbUp would
        // otherwise read $name$ as a placeholder, which collides with Postgres dollar quoting.
        var upgrader = DeployChanges.To
            .PostgresqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(typeof(DataBaseInitializer).Assembly)
            .WithScriptNameComparer(ScriptOrder)
            .WithTransactionPerScript()
            .WithExecutionTimeout(ScriptTimeout)
            .WithVariablesDisabled()
            .LogToTrace()
            .Build();

        if (!upgrader.IsUpgradeRequired())
        {
            logger.LogInformation("Database schema is up to date.");
            return;
        }

        DatabaseUpgradeResult result = upgrader.PerformUpgrade();

        if (!result.Successful)
        {
            // Fail startup here, where the cause is visible, instead of serving requests that all fail later.
            logger.LogError(result.Error, "Database migration failed on script {Script}.", result.ErrorScript?.Name);
            throw new InvalidOperationException(
                $"Database migration failed on script '{result.ErrorScript?.Name}'.", result.Error);
        }

        logger.LogInformation(
            "Database migration applied {Count} script(s): {Scripts}.",
            result.Scripts.Count(),
            string.Join(", ", result.Scripts.Select(s => s.Name)));
    }
}

/// <summary>
/// Compares embedded script names (<c>&lt;namespace&gt;.&lt;major&gt;.&lt;minor&gt;[.&lt;build&gt;[.&lt;revision&gt;]].sql</c>) by
/// version. Names without a version sort after versioned ones; ties fall back to ordinal order.
/// </summary>
internal sealed class VersionScriptNameComparer : IComparer<string>
{
    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null || y is null)
        {
            return x is null ? -1 : 1;
        }

        var (versionX, versionY) = (VersionOf(x), VersionOf(y));
        var byVersion = (versionX, versionY) switch
        {
            ({ } a, { } b) => a.CompareTo(b),
            (not null, null) => -1,
            (null, not null) => 1,
            _ => 0,
        };
        return byVersion != 0 ? byVersion : StringComparer.Ordinal.Compare(x, y);
    }

    /// <summary>The trailing numeric segments before <c>.sql</c>, e.g. <c>0.0.10</c>; null when there are fewer than two.</summary>
    private static Version? VersionOf(string name)
    {
        var stem = name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        var segments = stem.Split('.');
        var start = segments.Length;
        while (start > 0 && segments.Length - start < 4 && IsNumber(segments[start - 1]))
        {
            start--;
        }

        return segments.Length - start >= 2 && Version.TryParse(string.Join('.', segments[start..]), out var version)
            ? version
            : null;
    }

    private static bool IsNumber(string segment) => segment.Length > 0 && segment.All(char.IsAsciiDigit);
}
