using System.Text.Json;
using Maiordomus.Agent.Infrastructure.Claude;

namespace Maiordomus.Agent.Tests.Infrastructure.Claude;

public class McpConfigBuilderTests
{
    [Fact]
    public void Both_servers_are_local_stdio_processes_and_the_token_is_not_in_the_file()
    {
        var json = McpConfigBuilder.Build(new HooksServerCommand("maiordomus-agent", ["mcp-hooks"]), "agent-config", "run-dir", "session-1");

        Assert.DoesNotContain("Bearer", json);
        Assert.DoesNotContain("mdt_", json);
        using var doc = JsonDocument.Parse(json);
        var servers = doc.RootElement.GetProperty("mcpServers");
        Assert.Equal(["maiordomus", "hooks"], servers.EnumerateObject().Select(p => p.Name));

        var remote = servers.GetProperty("maiordomus");
        Assert.Equal("stdio", remote.GetProperty("type").GetString());
        Assert.Equal("maiordomus-agent", remote.GetProperty("command").GetString());
        Assert.Equal(["mcp-remote"], remote.GetProperty("args").EnumerateArray().Select(a => a.GetString()));

        var hooks = servers.GetProperty("hooks");
        Assert.Equal(["mcp-hooks"], hooks.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
        foreach (var server in new[] { remote, hooks })
        {
            var env = server.GetProperty("env");
            Assert.Equal("agent-config", env.GetProperty("MAIORDOMUS_AGENT_CONFIG_DIR").GetString());
            Assert.Equal("run-dir", env.GetProperty("MAIORDOMUS_RUN_STATE").GetString());
            Assert.Equal("session-1", env.GetProperty("MAIORDOMUS_RUN_SESSION").GetString());
        }
    }

    [Fact]
    public void A_framework_dependent_launch_keeps_the_assembly_for_the_proxy_too()
    {
        var json = McpConfigBuilder.Build(new HooksServerCommand("dotnet", ["agent.dll", "mcp-hooks"]), "cfg");

        var remote = JsonDocument.Parse(json).RootElement.GetProperty("mcpServers").GetProperty("maiordomus");
        Assert.Equal(["agent.dll", "mcp-remote"], remote.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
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
