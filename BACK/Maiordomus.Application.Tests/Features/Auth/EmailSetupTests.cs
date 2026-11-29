using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Infrastructure.Email;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Application.Tests.Features.Auth;

public class EmailSetupTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void Empty_settings_mean_not_configured_with_the_default_port()
    {
        var options = SmtpOptions.FromConfiguration(Config(new() { ["Smtp:Host"] = "", ["Smtp:Port"] = "" }));

        Assert.False(options.IsConfigured);
        Assert.Equal(587, options.Port);
    }

    [Fact]
    public void From_falls_back_to_the_user()
    {
        var options = SmtpOptions.FromConfiguration(Config(new()
        {
            ["Smtp:Host"] = "smtp.example.com",
            ["Smtp:Port"] = "465",
            ["Smtp:User"] = "mailer@example.com",
            ["Smtp:Password"] = "secret"
        }));

        Assert.True(options.IsConfigured);
        Assert.Equal(465, options.Port);
        Assert.Equal("mailer@example.com", options.From);
        Assert.Equal("secret", options.Password);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("70000")]
    public void A_bad_port_fails_startup(string port)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            SmtpOptions.FromConfiguration(Config(new() { ["Smtp:Port"] = port })));

        Assert.Contains("SMTP_PORT", error.Message);
    }

    [Fact]
    public void A_host_without_any_sender_address_fails_startup()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            SmtpOptions.FromConfiguration(Config(new() { ["Smtp:Host"] = "smtp.example.com" })));

        Assert.Contains("SMTP_FROM", error.Message);
    }

    [Fact]
    public void Production_refuses_to_start_without_SMTP()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddMaiordomusEmail(Config([]), new FakeEnvironment(Environments.Production)));

        Assert.Contains("SMTP_HOST", error.Message);
    }

    [Theory]
    [InlineData("Development", typeof(LogEmailSender))]
    [InlineData("Testing", typeof(LogEmailSender))]
    public void Without_SMTP_outside_Production_emails_are_logged(string environment, Type expected)
    {
        var services = new ServiceCollection().AddLogging().AddMaiordomusEmail(Config([]), new FakeEnvironment(environment));

        using var provider = services.BuildServiceProvider();
        Assert.IsType(expected, provider.GetRequiredService<IEmailSender>());
    }

    [Fact]
    public void With_SMTP_emails_go_through_SMTP()
    {
        var services = new ServiceCollection().AddLogging().AddMaiordomusEmail(
            Config(new() { ["Smtp:Host"] = "smtp.example.com", ["Smtp:From"] = "noreply@example.com" }),
            new FakeEnvironment(Environments.Production));

        using var provider = services.BuildServiceProvider();
        Assert.IsType<SmtpEmailSender>(provider.GetRequiredService<IEmailSender>());
    }

    [Fact]
    public void Builds_a_multipart_message_with_both_bodies()
    {
        var mime = SmtpEmailSender.BuildMessage("noreply@example.com", new EmailMessage("ana@example.com", "Hi", "text", "<p>html</p>"));

        Assert.Equal("noreply@example.com", mime.From.Mailboxes.Single().Address);
        Assert.Equal("ana@example.com", mime.To.Mailboxes.Single().Address);
        Assert.Equal("Hi", mime.Subject);
        Assert.Equal("text", mime.TextBody);
        Assert.Equal("<p>html</p>", mime.HtmlBody);
    }

    [Fact]
    public async Task The_log_sender_writes_the_body_only_when_asked()
    {
        var withBody = new CapturingLogger();
        var masked = new CapturingLogger();
        var message = new EmailMessage("ana@example.com", "Code", "Your code is 123456", null);

        await new LogEmailSender(withBody, logBody: true).SendAsync(message, TestContext.Current.CancellationToken);
        await new LogEmailSender(masked, logBody: false).SendAsync(message, TestContext.Current.CancellationToken);

        Assert.Contains("123456", Assert.Single(withBody.Lines));
        var line = Assert.Single(masked.Lines);
        Assert.DoesNotContain("123456", line);
        Assert.DoesNotContain("ana@example.com", line);
        Assert.Contains("a***@example.com", line);
    }

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CapturingLogger : ILogger<LogEmailSender>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}
