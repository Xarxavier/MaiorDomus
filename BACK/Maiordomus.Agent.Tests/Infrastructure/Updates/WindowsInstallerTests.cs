using Maiordomus.Agent.Infrastructure.Updates;

namespace Maiordomus.Agent.Tests.Infrastructure.Updates;

public class WindowsInstallerTests
{
    [Fact]
    public void Runs_the_servers_one_line_installer_in_powershell_with_separate_arguments()
    {
        var command = WindowsInstaller.Command(new Uri("https://maiordomus.example.com/install.ps1"))!;

        Assert.Equal("powershell.exe", command.FileName);
        Assert.Equal(
            ["-NoProfile", "-NoExit", "-ExecutionPolicy", "Bypass", "-Command", "irm 'https://maiordomus.example.com/install.ps1' | iex"],
            command.Arguments);
    }

    [Fact]
    public void Keeps_a_base_path()
    {
        var command = WindowsInstaller.Command(new Uri("https://maiordomus.example.com/base/install.ps1"))!;

        Assert.Equal("irm 'https://maiordomus.example.com/base/install.ps1' | iex", command.Arguments[^1]);
    }

    [Theory]
    [InlineData("https://maiordomus.example.com/a\u2019b/install.ps1", "a%E2%80%99b")]
    [InlineData("https://maiordomus.example.com/a\"b/install.ps1", "a%22b")]
    [InlineData("https://maiordomus.example.com/a b/install.ps1", "a%20b")]
    public void Quotes_and_spaces_reach_powershell_percent_encoded(string url, string encoded)
    {
        Assert.Contains(encoded, WindowsInstaller.Command(new Uri(url))!.Arguments[^1]);
    }

    [Theory]
    [InlineData("https://maiordomus.example.com/a'b/install.ps1")]
    [InlineData("https://m\u00e4iordomus.example.com/install.ps1")]
    [InlineData("file:///c:/install.ps1")]
    public void Refuses_urls_that_could_escape_the_quoted_literal(string url)
    {
        Assert.Null(WindowsInstaller.Command(new Uri(url)));
    }
}
