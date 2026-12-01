using Maiordomus.Agent.Application.Updates;
using Maiordomus.Agent.Cli;
using Maiordomus.Agent.Infrastructure.Updates;

namespace Maiordomus.Agent.Tests.Cli;

public class UpdateCommandTests
{
    private const string ServerUrl = "https://maiordomus.example.com";

    private readonly RecordingLauncher _launcher = new();
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<int> RunAsync(
        string? latest, bool isWindows = true, bool checkOnly = false, FixedChecker? checker = null,
        string answer = "y\n", bool canPrompt = true, bool assumeYes = false) =>
        new UpdateCommand(checker ?? new FixedChecker(latest), _launcher, isWindows, new StringReader(answer), canPrompt, _output, _error)
            .RunAsync(ServerUrl, checkOnly, assumeYes, Ct);

    [Fact]
    public async Task Always_asks_the_server_now_instead_of_the_daily_cache()
    {
        var checker = new FixedChecker("0.4.1");

        await RunAsync(null, checker: checker);

        Assert.Equal([true], checker.Forced);
    }

    [Fact]
    public async Task Up_to_date_says_so_and_launches_nothing()
    {
        var exit = await RunAsync("0.4.1");

        Assert.Equal(0, exit);
        Assert.Contains("0.4.1 is up to date", _output.ToString());
        Assert.Empty(_launcher.Launched);
    }

    [Fact]
    public async Task An_unknown_latest_version_is_an_error_and_launches_nothing()
    {
        var exit = await RunAsync(null);

        Assert.Equal(1, exit);
        Assert.Contains("https://maiordomus.example.com/downloads/agent.json", _error.ToString());
        Assert.Empty(_launcher.Launched);
    }

    [Fact]
    public async Task Check_only_reports_the_update_without_installing()
    {
        var exit = await RunAsync("0.4.2", checkOnly: true);

        Assert.Equal(0, exit);
        Assert.Contains("Update available: 0.4.1 -> 0.4.2", _output.ToString());
        Assert.Empty(_launcher.Launched);
    }

    [Fact]
    public async Task On_windows_a_newer_version_starts_the_servers_installer_and_exits()
    {
        var exit = await RunAsync("0.4.2");

        Assert.Equal(0, exit);
        var launched = Assert.Single(_launcher.Launched);
        Assert.Equal(WindowsInstaller.Command(new Uri("https://maiordomus.example.com/install.ps1")), launched, InstallerCommandComparer.Instance);
        Assert.Contains("Updating 0.4.1 -> 0.4.2", _output.ToString());
    }

    [Fact]
    public async Task Asks_before_launching_and_names_the_host_and_versions()
    {
        await RunAsync("0.4.2", answer: "Y\n");

        Assert.Contains("Will download and run the installer from maiordomus.example.com (0.4.1 -> 0.4.2). Continue? [y/N]", _output.ToString());
        Assert.Single(_launcher.Launched);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("n\n")]
    [InlineData("whatever\n")]
    [InlineData("")]
    public async Task Anything_but_yes_launches_nothing(string answer)
    {
        var exit = await RunAsync("0.4.2", answer: answer);

        Assert.Equal(0, exit);
        Assert.Contains("Not updated.", _output.ToString());
        Assert.Empty(_launcher.Launched);
    }

    [Fact]
    public async Task Yes_flag_skips_the_question()
    {
        var exit = await RunAsync("0.4.2", answer: "", canPrompt: false, assumeYes: true);

        Assert.Equal(0, exit);
        Assert.DoesNotContain("Continue?", _output.ToString());
        Assert.Single(_launcher.Launched);
    }

    [Fact]
    public async Task Without_a_console_to_ask_on_and_without_yes_it_only_prints_the_installer_line()
    {
        var exit = await RunAsync("0.4.2", answer: "y\n", canPrompt: false);

        Assert.Equal(1, exit);
        Assert.Contains("irm https://maiordomus.example.com/install.ps1 | iex", _error.ToString());
        Assert.Empty(_launcher.Launched);
    }

    [Fact]
    public async Task A_launch_failure_tells_the_user_how_to_run_the_installer()
    {
        _launcher.Succeeds = false;

        var exit = await RunAsync("0.4.2");

        Assert.Equal(1, exit);
        Assert.Contains("irm https://maiordomus.example.com/install.ps1 | iex", _error.ToString());
    }

    [Fact]
    public async Task Elsewhere_it_prints_the_manual_update_steps()
    {
        var exit = await RunAsync("0.4.2", isWindows: false);

        Assert.Equal(0, exit);
        Assert.Contains("dotnet publish BACK/Maiordomus.Agent", _output.ToString());
        Assert.Empty(_launcher.Launched);
    }

    private sealed class FixedChecker(string? latest) : IUpdateChecker
    {
        public List<bool> Forced { get; } = [];

        public Task<UpdateCheckResult> CheckAsync(bool force, CancellationToken ct)
        {
            Forced.Add(force);
            return Task.FromResult(new UpdateCheckResult("0.4.1", latest));
        }
    }

    private sealed class RecordingLauncher : IInstallerLauncher
    {
        public bool Succeeds { get; set; } = true;

        public List<InstallerCommand> Launched { get; } = [];

        public bool Launch(InstallerCommand command)
        {
            Launched.Add(command);
            return Succeeds;
        }
    }

    private sealed class InstallerCommandComparer : IEqualityComparer<InstallerCommand?>
    {
        public static readonly InstallerCommandComparer Instance = new();

        public bool Equals(InstallerCommand? x, InstallerCommand? y) =>
            x is not null && y is not null && x.FileName == y.FileName && x.Arguments.SequenceEqual(y.Arguments);

        public int GetHashCode(InstallerCommand? obj) => obj?.FileName.GetHashCode(StringComparison.Ordinal) ?? 0;
    }
}
