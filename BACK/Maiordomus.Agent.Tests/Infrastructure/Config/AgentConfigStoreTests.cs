using Maiordomus.Agent.Infrastructure.Config;

namespace Maiordomus.Agent.Tests.Infrastructure.Config;

public sealed class AgentConfigStoreTests : IDisposable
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
    public void Directory_comes_from_the_override_variable_when_set()
    {
        Assert.Equal("custom-dir", AgentConfigStore.ResolveDirectory(name => name == "MAIORDOMUS_AGENT_CONFIG_DIR" ? "custom-dir" : null));
    }

    [Fact]
    public void Directory_defaults_to_the_per_user_application_data_folder()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "maiordomus");

        Assert.Equal(expected, AgentConfigStore.ResolveDirectory(_ => null));
    }

    [Fact]
    public void Missing_file_loads_defaults()
    {
        var config = new AgentConfigStore(_dir).Load();

        Assert.Equal("claude", config.ClaudePath);
        Assert.Null(config.ServerUrl);
        Assert.Null(config.Token);
    }

    [Fact]
    public void Set_persists_every_supported_key()
    {
        var store = new AgentConfigStore(_dir);

        store.Set("serverUrl", "https://maiordomus.example.com");
        store.Set("token", "mdt_abcdefghijkl");
        store.Set("claudePath", "claude-custom");
        store.Set("workingDirectory", "work");
        store.Set("model", "sonnet");

        var config = new AgentConfigStore(_dir).Load();
        Assert.Equal(new AgentConfig("https://maiordomus.example.com", "mdt_abcdefghijkl", "claude-custom", "work", "sonnet"), config);
        Assert.Contains("\"serverUrl\"", File.ReadAllText(store.ConfigPath));
    }

    [Fact]
    public void Set_rejects_unknown_keys()
    {
        var error = Assert.Throws<AgentConfigException>(() => new AgentConfigStore(_dir).Set("password", "x"));

        Assert.Contains("password", error.Message);
    }

    [Fact]
    public void Set_rejects_plain_http_to_a_remote_server_and_keeps_the_previous_value()
    {
        var store = new AgentConfigStore(_dir);
        store.Set("serverUrl", "https://maiordomus.example.com");

        var error = Assert.Throws<AgentConfigException>(() => store.Set("serverUrl", "http://maiordomus.example.com"));

        Assert.Contains("https", error.Message);
        Assert.Equal("https://maiordomus.example.com", new AgentConfigStore(_dir).Load().ServerUrl);
    }

    [Fact]
    public void Set_accepts_plain_http_to_localhost_for_development()
    {
        var store = new AgentConfigStore(_dir);

        store.Set("serverUrl", "http://localhost:5180");

        Assert.Equal("http://localhost:5180", store.Load().ServerUrl);
    }

    [Fact]
    public void Set_rejects_non_http_server_url()
    {
        Assert.Throws<AgentConfigException>(() => new AgentConfigStore(_dir).Set("serverUrl", "ftp://maiordomus.example.com"));
    }

    [Fact]
    public void Set_with_empty_model_clears_it()
    {
        var store = new AgentConfigStore(_dir);
        store.Set("model", "sonnet");

        store.Set("model", "");

        Assert.Null(store.Load().Model);
    }

    [Fact]
    public void Show_masks_the_token()
    {
        var config = new AgentConfig("https://maiordomus.example.com", "mdt_abcdefghijkl", "claude", "work", null);

        var shown = string.Join('\n', AgentConfigStore.Show(config));

        Assert.DoesNotContain("abcdefghijkl", shown);
        Assert.Contains("token: mdt_****ijkl", shown);
        Assert.Contains("serverUrl: https://maiordomus.example.com", shown);
        Assert.Contains("model: (not set)", shown);
    }

    [Theory]
    [InlineData(null, "(not set)")]
    [InlineData("short", "****")]
    [InlineData("mdt_abcdefghijkl", "mdt_****ijkl")]
    public void Token_mask(string? token, string expected)
    {
        Assert.Equal(expected, AgentConfigStore.MaskToken(token));
    }

    [Fact]
    public void Missing_required_values_are_reported()
    {
        var missing = AgentConfigStore.MissingRequired(new AgentConfig(null, " ", "claude", null, null));

        Assert.Equal(["serverUrl", "token", "workingDirectory"], missing);
    }
}
