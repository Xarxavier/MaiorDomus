using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Reminders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Maiordomus.Application.Tests.Features.Reminders;

public class ReminderDispatchSetupTests
{
    [Fact]
    public async Task Without_a_bot_token_the_host_notifier_never_claims_delivery()
    {
        await using var factory = new TestHostFactory();

        // The channel adapter is registered first, so the logging fallback never replaces it.
        var notifier = factory.Services.GetRequiredService<IUserNotifier>();

        Assert.IsNotType<LogUserNotifier>(notifier);
        Assert.False(await notifier.NotifyAsync(Guid.NewGuid(), "⏰ test", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_logging_notifier_is_the_fallback_and_never_claims_delivery()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaiordomusReminderDispatch();
        await using var provider = services.BuildServiceProvider();

        var notifier = provider.GetRequiredService<IUserNotifier>();

        Assert.IsType<LogUserNotifier>(notifier);
        Assert.False(await notifier.NotifyAsync(Guid.NewGuid(), "⏰ test", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void A_registered_channel_notifier_wins_over_the_fallback()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IUserNotifier, ChannelNotifier>();

        services.AddMaiordomusReminderDispatch();

        var descriptor = Assert.Single(services, d => d.ServiceType == typeof(IUserNotifier));
        Assert.Equal(typeof(ChannelNotifier), descriptor.ImplementationType);
        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(ReminderDispatchWorker));
    }

    [Fact]
    public async Task The_test_host_runs_no_reminder_worker()
    {
        await using var factory = new TestHostFactory();

        Assert.DoesNotContain(factory.Services.GetServices<IHostedService>(), s => s is ReminderDispatchWorker);
    }

    [Fact]
    public void The_worker_polls_every_thirty_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), ReminderDispatchWorker.PollInterval);
    }

    private sealed class ChannelNotifier : IUserNotifier
    {
        public Task<bool> NotifyAsync(Guid userId, string text, CancellationToken ct) => Task.FromResult(true);
    }
}
