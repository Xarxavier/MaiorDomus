using Maiordomus.Agent.Infrastructure.Hooks;

namespace Maiordomus.Agent.Tests.Infrastructure.Hooks;

/// <summary>
/// Regression for command injection through Windows batch scripts: <c>cmd.exe</c> re-parses the
/// command line of a <c>.cmd</c>/<c>.bat</c> file, so a quoted hook argument could run a second command.
/// </summary>
public class BatchScriptInjectionTests
{
    [Fact]
    public async Task A_batch_script_hook_never_runs_an_injected_command()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "cmd.exe argument parsing only exists on Windows.");
        var folder = Directory.CreateTempSubdirectory("maiordomus-hook-").FullName;
        try
        {
            await ProbeAsync(folder);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task ProbeAsync(string folder)
    {
        var script = Path.Combine(folder, "backup.cmd");
        var marker = Path.Combine(folder, "INJECTED");
        await File.WriteAllTextAsync(script, "@echo off\r\necho label=%1\r\n", TestContext.Current.CancellationToken);
        var hook = new HookDefinition("backup", "d", script, ["{label}"], new Dictionary<string, string> { ["label"] = "Label." }, TimeSpan.FromSeconds(10));
        var catalog = new HooksToolCatalog([hook], new ProcessHookExecutor());
        Assert.SkipWhen(marker.Contains(' '), "The probe writes its marker through an unquoted path.");
        var value = System.Text.Json.JsonSerializer.SerializeToElement($"x\" & echo INJECTED> {marker} & rem \"");

        var result = await catalog.CallAsync("backup", [new("label", value)], TestContext.Current.CancellationToken);

        Assert.False(File.Exists(marker), "The injected command ran.");
        Assert.True(result.IsError);
        Assert.Contains(".cmd/.bat", Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(Assert.Single(result.Content)).Text);
    }
}
