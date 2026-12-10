using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.Logging.Abstractions;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Telegram;

public class TelegramCommandMenuTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_command_menu_is_published_at_startup_with_every_command()
    {
        var telegram = new FakeTelegramApi();
        using var service = new TelegramCommandMenuService(telegram, NullLogger<TelegramCommandMenuService>.Instance);

        await service.StartAsync(Ct);
        await service.ExecuteTask!;

        var menu = Assert.Single(telegram.CommandMenus);
        Assert.Equal(["panel", "work", "home", "asistente", "pcs", "pc", "tabs", "tab", "clear", "new", "workoff", "workon", "echo", "sleep", "wake", "status", "queue", "topics_reset", "help"], menu.Select(c => c.Command));
        Assert.All(menu, c => Assert.InRange(c.Description.Length, 1, 256));
    }

    [Fact]
    public async Task A_failing_menu_update_is_ignored()
    {
        var telegram = new FakeTelegramApi { CommandMenuFailure = new HttpRequestException("down") };
        using var service = new TelegramCommandMenuService(telegram, NullLogger<TelegramCommandMenuService>.Instance);

        await service.StartAsync(Ct);
        await service.ExecuteTask!;

        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
    }
}
