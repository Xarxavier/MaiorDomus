using System.Text.Json;
using Maiordomus.Agent.Infrastructure.Claude;

namespace Maiordomus.Agent.Tests.Infrastructure.Claude;

public class McpConfigBuilderTests
{
    [Fact]
    public void Declares_the_remote_server_with_bearer_token_and_the_local_hooks_server()
    {
        var json = McpConfigBuilder.Build(
            new Uri("https://maiordomus.example.com/api/mcp"),
            "mdt_secret",
            new HooksServerCommand("maiordomus-agent", ["mcp-hooks"]),
            "agent-config");

        using var doc = JsonDocument.Parse(json);
        var servers = doc.RootElement.GetProperty("mcpServers");
        Assert.Equal(["maiordomus", "hooks"], servers.EnumerateObject().Select(p => p.Name));

        var remote = servers.GetProperty("maiordomus");
        Assert.Equal("http", remote.GetProperty("type").GetString());
        Assert.Equal("https://maiordomus.example.com/api/mcp", remote.GetProperty("url").GetString());
        Assert.Equal("Bearer mdt_secret", remote.GetProperty("headers").GetProperty("Authorization").GetString());

        var hooks = servers.GetProperty("hooks");
        Assert.Equal("stdio", hooks.GetProperty("type").GetString());
        Assert.Equal("maiordomus-agent", hooks.GetProperty("command").GetString());
        Assert.Equal(["mcp-hooks"], hooks.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal("agent-config", hooks.GetProperty("env").GetProperty("MAIORDOMUS_AGENT_CONFIG_DIR").GetString());
    }

    [Fact]
    public void Hooks_command_for_framework_dependent_launch_uses_dotnet_and_the_assembly()
    {
        var command = HooksServerCommand.ForCurrentProcess(
            Path.Combine("tools", "dotnet.exe"),
            Path.Combine("app", "maiordomus-agent.dll"));

        Assert.Equal(Path.Combine("tools", "dotnet.exe"), command.Command);
        Assert.Equal([Path.Combine("app", "maiordomus-agent.dll"), "mcp-hooks"], command.Args);
    }

    [Fact]
    public void Hooks_command_for_native_launch_uses_the_executable()
    {
        var command = HooksServerCommand.ForCurrentProcess(
            Path.Combine("app", "maiordomus-agent"),
            Path.Combine("app", "maiordomus-agent.dll"));

        Assert.Equal(Path.Combine("app", "maiordomus-agent"), command.Command);
        Assert.Equal(["mcp-hooks"], command.Args);
    }
}
