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

    // Virtual only so host tests can swap in a no-op.
    public virtual void Initialize()
    {
        // The database itself must already exist. Variables are disabled because DbUp would
        // otherwise read $name$ as a placeholder, which collides with Postgres dollar quoting.
        var upgrader = DeployChanges.To
            .PostgresqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(typeof(DataBaseInitializer).Assembly)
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
