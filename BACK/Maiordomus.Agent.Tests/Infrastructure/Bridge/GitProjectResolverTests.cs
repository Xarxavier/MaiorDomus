using Maiordomus.Agent.Infrastructure.Bridge;
using Microsoft.Extensions.Time.Testing;

namespace Maiordomus.Agent.Tests.Infrastructure.Bridge;

public sealed class GitProjectResolverTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maiordomus-project-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();

    [Theory]
    [InlineData("git@example.com:Owner/Repo.git", "example.com/owner/repo")]
    [InlineData("https://user:tok@example.com/Owner/Repo", "example.com/owner/repo")]
    [InlineData("ssh://git@example.com:2222/group/sub/repo.git", "example.com/group/sub/repo")]
    [InlineData("https://gitlab.example.com/group/sub/repo.git", "gitlab.example.com/group/sub/repo")]
    public void The_contract_examples_normalize(string url, string expected)
    {
        Assert.Equal(expected, GitProjectResolver.Normalize(url));
    }

    [Theory]
    [InlineData("https://user@example.com/owner/repo")]
    [InlineData("https://user:secret@example.com/owner/repo")]
    [InlineData("git+ssh://deploy:secret@example.com/owner/repo")]
    public void Credentials_are_never_kept(string url)
    {
        var project = GitProjectResolver.Normalize(url);

        Assert.Equal("example.com/owner/repo", project);
        Assert.DoesNotContain("secret", project);
        Assert.DoesNotContain("user", project);
    }

    [Theory]
    [InlineData("https://example.com:8443/owner/repo")]
    [InlineData("http://example.com:80/owner/repo")]
    [InlineData("git://example.com:9418/owner/repo")]
    [InlineData("ssh://example.com:22/owner/repo")]
    public void The_port_is_dropped(string url)
    {
        Assert.Equal("example.com/owner/repo", GitProjectResolver.Normalize(url));
    }

    [Theory]
    [InlineData("example.com:owner/repo.git")]
    [InlineData("deploy@example.com:owner/repo")]
    [InlineData("deploy@example.com:/owner/repo/")]
    public void Scp_like_remotes_become_host_and_path(string url)
    {
        Assert.Equal("example.com/owner/repo", GitProjectResolver.Normalize(url));
    }

    [Theory]
    [InlineData("https://Example.COM//Owner/Repo.git/")]
    [InlineData("https://example.com/owner/repo/")]
    [InlineData("https://example.com/owner/repo.git")]
    public void Trailing_slash_and_dot_git_are_stripped_leading_slashes_collapsed_and_all_lowercased(string url)
    {
        Assert.Equal("example.com/owner/repo", GitProjectResolver.Normalize(url));
    }

    [Theory]
    [InlineData("file:///srv/git/repo.git")]
    [InlineData("/srv/git/repo.git")]
    [InlineData("../repo")]
    [InlineData("./repo")]
    [InlineData(@"C:\git\repo")]
    [InlineData("C:/git/repo")]
    [InlineData(@"\\share\git\repo")]
    public void Local_remotes_have_no_project(string url)
    {
        Assert.Null(GitProjectResolver.Normalize(url));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.com")]
    [InlineData("https://example.com/")]
    [InlineData("https://exa_mple.com/owner/repo")]
    [InlineData("https://example.com/owner/re po")]
    [InlineData("https://example.com/owner/repo?x=1")]
    [InlineData("https://example.com/owner/rep%6F")]
    [InlineData("https://example.com/own\u00e9r/repo")]
    [InlineData("https://example.com/owner/\nrepo")]
    public void Urls_with_invalid_characters_or_no_path_have_no_project(string? url)
    {
        Assert.Null(GitProjectResolver.Normalize(url));
    }

    [Fact]
    public void Projects_longer_than_200_characters_are_refused()
    {
        Assert.Null(GitProjectResolver.Normalize("https://example.com/owner/" + new string('r', 200)));
        Assert.NotNull(GitProjectResolver.Normalize("https://example.com/owner/" + new string('r', 150)));
    }

    [Fact]
    public void The_origin_of_the_repository_containing_the_cwd_is_its_project()
    {
        var repo = Repo("app", """
            [core]
            	bare = false
            [remote "upstream"]
            	url = git@example.com:other/fork.git
            [remote "origin"]
            	url = git@example.com:Owner/Repo.git
            	fetch = +refs/heads/*:refs/remotes/origin/*
            """);
        var nested = Directory.CreateDirectory(Path.Combine(repo, "src", "deep")).FullName;

        Assert.Equal("example.com/owner/repo", Resolver().ProjectOf(nested));
    }

    [Fact]
    public void Without_origin_the_first_remote_with_a_url_is_used()
    {
        var repo = Repo("app", """
            [remote "nourl"]
            	fetch = +refs/heads/*:refs/remotes/nourl/*
            [remote "upstream"]
            	url = https://example.com/first/repo
            [remote "mirror"]
            	url = https://example.com/second/repo
            """);

        Assert.Equal("example.com/first/repo", Resolver().ProjectOf(repo));
    }

    [Fact]
    public void A_worktree_git_file_is_followed_to_the_common_config()
    {
        var main = Repo("main", """
            [remote "origin"]
            	url = https://example.com/owner/repo.git
            """);
        var gitdir = Directory.CreateDirectory(Path.Combine(main, ".git", "worktrees", "wt")).FullName;
        File.WriteAllText(Path.Combine(gitdir, "commondir"), "../..\n");
        var worktree = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {gitdir}\n");

        Assert.Equal("example.com/owner/repo", Resolver().ProjectOf(worktree));
    }

    [Fact]
    public void A_relative_gitdir_file_is_resolved_against_its_folder()
    {
        var gitdir = Directory.CreateDirectory(Path.Combine(_dir, "modules", "sub")).FullName;
        File.WriteAllText(Path.Combine(gitdir, "config"), "[remote \"origin\"]\n\turl = git@example.com:owner/sub.git\n");
        var sub = Directory.CreateDirectory(Path.Combine(_dir, "work", "sub")).FullName;
        File.WriteAllText(Path.Combine(sub, ".git"), "gitdir: ../../modules/sub");

        Assert.Equal("example.com/owner/sub", Resolver().ProjectOf(sub));
    }

    [Fact]
    public void A_folder_outside_any_repository_a_repo_without_remote_and_no_cwd_have_no_project()
    {
        var plain = Directory.CreateDirectory(Path.Combine(_dir, "plain")).FullName;
        var bare = Repo("noremote", "[core]\n\tbare = false\n");
        var resolver = Resolver();

        Assert.Null(resolver.ProjectOf(null));
        Assert.Null(resolver.ProjectOf(""));
        Assert.Null(resolver.ProjectOf(Path.Combine(_dir, "missing")));
        Assert.Null(resolver.ProjectOf(bare));
        Assert.Null(resolver.ProjectOf(plain));
    }

    [Fact]
    public void A_local_or_invalid_remote_has_no_project()
    {
        var repo = Repo("local", "[remote \"origin\"]\n\turl = /srv/git/repo.git\n");

        Assert.Null(Resolver().ProjectOf(repo));
    }

    [Fact]
    public void A_cwd_is_read_once_until_the_cache_entry_expires()
    {
        var repo = Repo("cached", "[remote \"origin\"]\n\turl = https://example.com/owner/before\n");
        var resolver = Resolver();
        Assert.Equal("example.com/owner/before", resolver.ProjectOf(repo));

        File.WriteAllText(Path.Combine(repo, ".git", "config"), "[remote \"origin\"]\n\turl = https://example.com/owner/after\n");
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal("example.com/owner/before", resolver.ProjectOf(repo));

        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("example.com/owner/after", resolver.ProjectOf(repo));
    }

    private GitProjectResolver Resolver() => new(_time, TimeSpan.FromSeconds(60));

    private string Repo(string name, string config)
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;
        var git = Directory.CreateDirectory(Path.Combine(root, ".git")).FullName;
        File.WriteAllText(Path.Combine(git, "config"), config);
        return root;
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
