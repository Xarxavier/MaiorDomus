using Maiordomus.Agent.Infrastructure;
using Maiordomus.Agent.Infrastructure.Workspace;
using Maiordomus.Agent.Protocol;
using Maiordomus.Agent.Tests.Support;

namespace Maiordomus.Agent.Tests.Infrastructure.Workspace;

public sealed class WorkspaceClonerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maiordomus-clone-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeGit _git = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WorkspaceCloner Cloner(string? layout = null) => new(_root, layout, _git);

    private static WorkspaceCommandFrame Clone(string url) => new("w-1", WorkspaceCommandKind.Clone, url);

    private string Under(params string[] parts) => Path.Combine([_root, .. parts]);

    [Theory]
    [InlineData("http://github.com/acme/rocket")]
    [InlineData("ssh://git@example.com/acme/rocket")]
    [InlineData("https://user:secret@example.com/acme/rocket")]
    [InlineData("https://token@example.com/acme/rocket")]
    [InlineData("https://github.com/acme/rocket?x=1")]
    [InlineData("https://github.com/acme/rocket#main")]
    [InlineData("https://github.com:443/acme/rocket")]
    [InlineData("https://github.com/-upload-pack=touch/rocket")]
    [InlineData("https://github.com/acme/--upload-pack=x")]
    [InlineData("https://github.com/acme/../../outside")]
    [InlineData("https://github.com/../rocket")]
    [InlineData("https://github.com/acme/rocket%2F..%2F..")]
    [InlineData("https://github.com/acme\\rocket")]
    [InlineData("https://github.com/rocket")]
    [InlineData("https://github.com/acme/.git")]
    [InlineData("https://localhost/acme/rocket")]
    [InlineData("https://127.0.0.1/acme/rocket")]
    [InlineData("-https://github.com/acme/rocket")]
    [InlineData("https://github.com/acme/rocket launcher")]
    [InlineData("https://g\u0456thub.com/acme/rocket")]
    [InlineData("https://b\u00FCcher.example/acme/rocket")]
    [InlineData("https://github.com/acme/rocket.")]
    [InlineData("https://github.com/acme./rocket")]
    [InlineData("https://github.com/.../rocket")]
    [InlineData("https://github.com/acme/rocket..git")]
    public async Task Urls_that_are_not_plain_https_are_refused_and_git_never_runs(string url)
    {
        var result = await Cloner().ExecuteAsync(Clone(url), Ct);

        Assert.Equal(new BridgeResultFrame("w-1", false, "invalid"), result);
        Assert.Empty(_git.Calls);
    }

    [Fact]
    public async Task Github_repositories_go_to_root_github_owner_repo_without_the_git_suffix()
    {
        var result = await Cloner().ExecuteAsync(Clone("https://github.com/Acme/rocket.git"), Ct);

        var destination = Under("github", "Acme", "rocket");
        Assert.Equal(new BridgeResultFrame("w-1", true, null, destination), result);
        var (arguments, environment, timeout) = Assert.Single(_git.Calls);
        Assert.Equal(["clone", "https://github.com/Acme/rocket.git", destination], arguments);
        Assert.DoesNotContain(arguments.Skip(1), a => a.StartsWith('-'));
        Assert.Equal("0", environment["GIT_TERMINAL_PROMPT"]);
        Assert.Equal("never", environment["GCM_INTERACTIVE"]);
        Assert.Equal(WorkspaceCloner.DefaultTimeout, timeout);
        Assert.True(Directory.Exists(Under("github", "Acme")));
    }

    [Fact]
    public async Task Other_hosts_keep_their_host_and_full_path()
    {
        var result = await Cloner().ExecuteAsync(Clone("https://GitLab.example.com/group/sub/tool"), Ct);

        Assert.Equal(Under("gitlab.example.com", "group", "sub", "tool"), result.Path);
    }

    [Fact]
    public async Task A_configured_layout_is_used_for_every_host()
    {
        var result = await Cloner("{root}/{host}/{owner}/{repo}").ExecuteAsync(Clone("https://github.com/acme/rocket"), Ct);

        Assert.Equal(Under("github.com", "acme", "rocket"), result.Path);
    }

    [Theory]
    [InlineData("{root}/../{repo}")]
    [InlineData("{root}/x/../../{repo}")]
    [InlineData("/elsewhere/{repo}")]
    [InlineData("{root}")]
    public void A_layout_that_leaves_the_projects_root_gives_no_destination(string layout)
    {
        var source = CloneLayout.Parse("https://github.com/acme/rocket")!;

        Assert.Null(CloneLayout.Destination(source, _root, layout));
    }

    [Theory]
    [InlineData(@"\\invalid.example\share\dev")]
    [InlineData("//invalid.example/share/dev")]
    [InlineData(@"\\?\D:\work")]
    [InlineData(@"\\.\D:\work")]
    [InlineData("relative")]
    public void A_network_device_or_relative_projects_root_gives_no_destination(string root)
    {
        var source = CloneLayout.Parse("https://github.com/acme/rocket")!;

        Assert.Null(CloneLayout.Destination(source, root, null));
    }

    [Fact]
    public async Task A_layout_outside_the_root_is_refused_before_git_runs()
    {
        var result = await Cloner("{root}/../{repo}").ExecuteAsync(Clone("https://github.com/acme/rocket"), Ct);

        Assert.Equal(new BridgeResultFrame("w-1", false, "invalid"), result);
        Assert.Empty(_git.Calls);
    }

    [Fact]
    public async Task An_existing_non_empty_folder_is_never_touched_and_its_path_comes_back()
    {
        var destination = Directory.CreateDirectory(Under("github", "acme", "rocket")).FullName;
        File.WriteAllText(Path.Combine(destination, "README.md"), "mine");

        var resolve = await Cloner().ExecuteAsync(new WorkspaceCommandFrame("w-0", WorkspaceCommandKind.Resolve, "https://github.com/acme/rocket"), Ct);
        var clone = await Cloner().ExecuteAsync(Clone("https://github.com/acme/rocket"), Ct);

        Assert.Equal(new BridgeResultFrame("w-0", true, null, destination, Exists: true), resolve);
        Assert.Equal(new BridgeResultFrame("w-1", false, "repo_exists", destination), clone);
        Assert.Empty(_git.Calls);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(destination, "README.md")));
    }

    [Fact]
    public async Task Resolve_reports_a_free_destination_and_changes_nothing()
    {
        var result = await Cloner().ExecuteAsync(new WorkspaceCommandFrame("w-0", WorkspaceCommandKind.Resolve, "https://github.com/acme/rocket"), Ct);

        Assert.Equal(new BridgeResultFrame("w-0", true, null, Under("github", "acme", "rocket"), Exists: false), result);
        Assert.Empty(_git.Calls);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task A_failing_or_slow_git_is_reported_with_a_code_only()
    {
        _git.Next = new ProcessResult(128, string.Empty, "fatal: could not read Username", TimedOut: false);
        var failed = await Cloner().ExecuteAsync(Clone("https://github.com/acme/private"), Ct);
        _git.Next = new ProcessResult(-1, string.Empty, string.Empty, TimedOut: true);
        var slow = await Cloner().ExecuteAsync(Clone("https://github.com/acme/huge"), Ct);

        Assert.Equal(new BridgeResultFrame("w-1", false, "clone_failed", Under("github", "acme", "private")), failed);
        Assert.Equal(new BridgeResultFrame("w-1", false, "timeout", Under("github", "acme", "huge")), slow);
    }

    [Fact]
    public async Task The_result_goes_back_to_the_server()
    {
        var server = new FakeAgentConnection();

        await Cloner().HandleAsync(Clone("https://github.com/acme/rocket"), server, Ct);

        Assert.Equal(new BridgeResultFrame("w-1", true, null, Under("github", "acme", "rocket")), Assert.Single(server.Sent));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FakeGit : IGitRunner
    {
        public List<(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment, TimeSpan Timeout)> Calls { get; } = [];

        public ProcessResult Next { get; set; } = new(0, string.Empty, string.Empty, TimedOut: false);

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, TimeSpan timeout, CancellationToken ct)
        {
            Calls.Add((arguments, environment, timeout));
            return Task.FromResult(Next);
        }
    }
}
