using Maiordomus.Application;
using Maiordomus.Application.Common.Options;
using Maiordomus.Host;
using Maiordomus.Host.Agents;
using Maiordomus.Host.Endpoints;
using Maiordomus.Host.Mcp;
using Maiordomus.Host.Persistence;
using Maiordomus.Host.Reminders;
using Maiordomus.Host.Security;
using Maiordomus.Infrastructure.Email;
using Maiordomus.Host.Serialization;
using Maiordomus.Host.StaticSite;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Maiordomus.Infrastructure.Telegram;
using Maiordomus.Infrastructure.Transcription;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);

// Must run before any configuration value is read below.
builder.Configuration.AddMaiordomusEnvironmentVariables();

// One JSON contract for the whole API: camelCase, string enums.
builder.Services.ConfigureHttpJsonOptions(options => JsonSetup.Configure(options.SerializerOptions));

// Binding failures must reach the exception handler; by default they only throw in Development.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

var inMemoryDatabase = ConfigHandler.UseInMemoryDatabase(
    builder.Configuration[ConfigHandler.DatabaseProviderKey], builder.Environment.IsDevelopment());

builder.Services.AddMaiordomusApplication();
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.Section));
builder.Services.Configure<AppOptions>(builder.Configuration.GetSection(AppOptions.Section));
builder.Services.AddMaiordomusEmail(builder.Configuration, builder.Environment);
builder.Services.AddMaiordomusSecurity();
builder.Services.AddMaiordomusAgentRelay();
builder.Services.AddMaiordomusTelegram(builder.Configuration);
builder.Services.AddMaiordomusTranscription(builder.Configuration);
builder.Services.AddMaiordomusMcp();
if (inMemoryDatabase)
{
    builder.Services.AddMaiordomusInMemoryPersistence();
}
else
{
    builder.Services.AddMaiordomusPersistence(builder.Configuration);
}

// A reverse proxy on the same host terminates TLS; loopback is trusted by default.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

// MCP tools read the caller from the current request.
builder.Services.AddHttpContextAccessor();

// Keep last among service registrations: the logging notifier is only a fallback for a missing channel adapter.
builder.Services.AddMaiordomusReminderDispatch();

var app = builder.Build();

// Fails startup when the schema cannot be applied, instead of serving requests that all fail later.
if (inMemoryDatabase)
{
    app.Logger.LogWarning("DB_PROVIDER=InMemory: data lives in this process only");
}
else
{
    app.MigrateDatabase();
}

app.UseForwardedHeaders();
app.UseMaiordomusStaticSite();
app.UseRouting();
app.UseApiExceptionHandler();
// The agent relay (/api/agent/ws); the agent answers pings, so no extra keep-alive tuning is needed.
app.UseWebSockets();
app.UseMaiordomusSecurity();

app.MapApiEndpoints();
app.MapMaiordomusSiteFallback();

app.Run();

// Exposed so the test project can host the app through WebApplicationFactory<Program>.
public partial class Program;
