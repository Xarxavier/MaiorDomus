using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Auth;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Search;
using Maiordomus.Host.Reminders;
using Maiordomus.Infrastructure.Email;
using Maiordomus.Infrastructure.Telegram;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maiordomus.Application.Tests.Support;

/// <summary>
/// Hosts the real Host project in memory. DbUp is replaced by a no-op and IMaiordomusDb by an EF
/// in-memory database private to this factory. Settings go in through UseSetting, which is visible
/// to Program.cs while it registers services.
/// </summary>
public sealed class TestHostFactory : WebApplicationFactory<Program>
{
    public const string FakeConnectionString = "Host=nowhere;Database=x;Username=u;Password=p";

    private readonly DbContextOptions<MaiordomusDbContext> _dbOptions =
        InMemoryDb.Options(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot());

    public Dictionary<string, string?> Settings { get; } = new()
    {
        ["ConnectionStrings:Maiordomus"] = FakeConnectionString,
        ["Auth:AdminEmail"] = AdminEmail
    };

    /// <summary>The bootstrap admin every test host is configured with.</summary>
    public const string AdminEmail = "admin@example.com";

    /// <summary>Hosting environment; "Testing" unless a test needs Development or Production behavior.</summary>
    public string EnvironmentName { get; set; } = "Testing";

    /// <summary>False simulates a database the host cannot reach.</summary>
    public bool DatabaseReachable { get; set; } = true;

    /// <summary>Static files folder; null keeps the Host's own wwwroot (absent unless CI copied the site there).</summary>
    public string? WebRoot { get; set; }

    /// <summary>Last-word service overrides (fakes of external systems), applied after the app's own registrations.</summary>
    public Action<IServiceCollection>? TestServices { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);
        if (WebRoot is not null)
        {
            builder.UseWebRoot(WebRoot);
        }

        // On Windows the default host also logs warnings to the Windows Event Log; hundreds of
        // test hosts would flood it. Tests assert on behavior, not on log output.
        builder.ConfigureLogging(logging => logging.ClearProviders());
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DataBaseInitializer>();
            services.AddSingleton<DataBaseInitializer>(new NoopInitializer());
            // Queued emails stay in the outbox, where tests read the codes they must type.
            // Tests never talk to the real Bot API, even when a test configures a bot token.
            foreach (var worker in services.Where(d => d.ServiceType == typeof(IHostedService)
                         && (d.ImplementationType == typeof(EmailOutboxWorker) || d.ImplementationType == typeof(TelegramPollingService))).ToList())
            {
                services.Remove(worker);
            }
            // Reminders are dispatched by tests calling the handler, never by a background tick.
            foreach (var worker in services.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(ReminderDispatchWorker)).ToList())
            {
                services.Remove(worker);
            }
            services.RemoveAll<IMaiordomusDb>();
            services.AddScoped<IMaiordomusDb>(_ => DatabaseReachable
                ? new MaiordomusDbContext(_dbOptions)
                : new UnreachableDb(_dbOptions));
            // The Postgres search needs real SQL; the in-memory one reads the same test database.
            services.RemoveAll<IObservationSearch>();
            services.AddScoped<IObservationSearch, InMemoryObservationSearch>();
            services.RemoveAll<IMessageSearch>();
            services.AddScoped<IMessageSearch, InMemoryMessageSearch>();
            // The atomic attempt counter uses ExecuteUpdate, which needs real SQL as well.
            services.RemoveAll<ILoginCodeAttempts>();
            services.AddScoped<ILoginCodeAttempts, InMemoryLoginCodeAttempts>();
            TestServices?.Invoke(services);
        });
    }

    /// <summary>A context over this host's database, for arranging rows and asserting on them.</summary>
    public MaiordomusDbContext Db() => new(_dbOptions);

    private sealed class NoopInitializer() : DataBaseInitializer("unused", NullLogger<DataBaseInitializer>.Instance)
    {
        public override void Initialize()
        {
        }
    }

    private sealed class UnreachableDb(DbContextOptions<MaiordomusDbContext> options) : MaiordomusDbContext(options)
    {
        public override Task<bool> CanConnectAsync(CancellationToken ct) => Task.FromResult(false);
    }
}
