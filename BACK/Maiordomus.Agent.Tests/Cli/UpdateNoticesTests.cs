using Maiordomus.Agent.Application.Updates;
using Maiordomus.Agent.Cli;
using Maiordomus.Agent.Infrastructure.Config;

namespace Maiordomus.Agent.Tests.Cli;

public sealed class UpdateNoticesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maiordomus-agent-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void The_notice_is_printed_only_when_the_server_has_a_newer_version()
    {
        using var newer = new StringWriter();
        using var same = new StringWriter();
        using var unknown = new StringWriter();

        Assert.True(UpdateNotices.Write(newer, new UpdateCheckResult("0.4.1", "0.4.2")));
        Assert.False(UpdateNotices.Write(same, new UpdateCheckResult("0.4.1", "0.4.1")));
        Assert.False(UpdateNotices.Write(unknown, new UpdateCheckResult("0.4.1", null)));

        Assert.Contains("Update available: 0.4.1 -> 0.4.2. Run `maiordomus-agent update` to install it.", newer.ToString());
        Assert.Empty(same.ToString());
        Assert.Empty(unknown.ToString());
    }

    [Theory]
    [InlineData("0.4.2", "[warn] agent 0.4.1, 0.4.2 available")]
    [InlineData("0.4.1", "[ok] agent 0.4.1 (up to date)")]
    [InlineData(null, "[ok] agent 0.4.1 (latest version unknown)")]
    public void Doctor_reports_a_newer_agent_as_a_warning_never_a_failure(string? latest, string line)
    {
        Assert.Equal(line, DoctorCommand.VersionLine(new UpdateCheckResult("0.4.1", latest)));
    }

    [Fact]
    public void There_is_no_check_without_a_usable_server_url()
    {
        var store = new AgentConfigStore(_dir);
        using var http = new HttpClient();

        Assert.Null(UpdateNotices.CheckerFor(store, http));

        store.Save(AgentConfig.Empty with { ServerUrl = "http://maiordomus.example.com" });
        Assert.Null(UpdateNotices.CheckerFor(store, http));

        store.Save(AgentConfig.Empty with { ServerUrl = "https://maiordomus.example.com" });
        Assert.NotNull(UpdateNotices.CheckerFor(store, http));
    }

    [Fact]
    public async Task A_broken_config_file_means_no_check_rather_than_an_error()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(Path.Combine(_dir, AgentConfigStore.FileName), "{ not json", TestContext.Current.CancellationToken);
        using var http = new HttpClient();

        Assert.Null(UpdateNotices.CheckerFor(new AgentConfigStore(_dir), http));
    }
}
