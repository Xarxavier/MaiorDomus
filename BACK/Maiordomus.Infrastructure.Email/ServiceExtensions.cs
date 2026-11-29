using Maiordomus.Application.Common.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Email;

public static class ServiceExtensions
{
    /// <summary>
    /// Registers the outbox worker and the sender. Production refuses to start without SMTP: sign-in
    /// codes could never reach anybody. Elsewhere a missing SMTP server falls back to logging, with the
    /// body (the code) only in Development.
    /// </summary>
    public static IServiceCollection AddMaiordomusEmail(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var options = SmtpOptions.FromConfiguration(configuration);
        if (!options.IsConfigured && environment.IsProduction())
        {
            throw new InvalidOperationException("SMTP_HOST is required in Production, otherwise sign-in codes cannot be delivered.");
        }

        services.AddSingleton(options);
        if (options.IsConfigured)
        {
            services.AddSingleton<IEmailSender, SmtpEmailSender>();
        }
        else
        {
            var logBody = environment.IsDevelopment();
            services.AddSingleton<IEmailSender>(sp => new LogEmailSender(sp.GetRequiredService<ILogger<LogEmailSender>>(), logBody));
        }

        services.AddScoped<EmailOutboxDispatcher>();
        services.AddHostedService<EmailOutboxWorker>();
        return services;
    }
}
