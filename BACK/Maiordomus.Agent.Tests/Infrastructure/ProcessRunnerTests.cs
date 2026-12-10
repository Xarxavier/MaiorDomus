using Maiordomus.Agent.Infrastructure;

namespace Maiordomus.Agent.Tests.Infrastructure;

public class ProcessRunnerTests
{
    // dotnet is the one executable guaranteed on every machine that can run these tests.
    [Fact]
    public async Task Output_over_the_stdout_limit_kills_the_process_and_is_reported()
    {
        var result = await ProcessRunner.RunAsync("dotnet", ["--help"], null, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken, maxStdoutChars: 50);

        Assert.True(result.OutputLimitExceeded);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task A_stdout_line_filter_sees_every_line_and_only_kept_lines_are_captured_and_count_toward_the_limit()
    {
        var seen = new List<string>();
        var result = await ProcessRunner.RunAsync(
            "dotnet", ["--help"], null, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken, maxStdoutChars: 50,
            stdoutLines: line =>
            {
                lock (seen)
                {
                    seen.Add(line);
                }

                // Blank lines only: a few characters in all, far below the limit the whole output passes.
                return line.Length == 0;
            });

        Assert.False(result.OutputLimitExceeded);
        Assert.Equal(0, result.ExitCode);
        Assert.True(seen.Count > 5);
        Assert.True(seen.Sum(l => l.Length + 1) > 50);
        Assert.Equal(new string('\n', seen.Count(l => l.Length == 0)), result.StandardOutput);
    }

    [Fact]
    public async Task A_process_that_exits_without_reading_its_input_is_still_reported_normally()
    {
        // Far more than a pipe buffer: the write hits a closed pipe once dotnet has printed its version and exited.
        var input = new string('x', 32 * 1024 * 1024);

        var result = await ProcessRunner.RunAsync(
            "dotnet", ["--version"], null, TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken, standardInput: input);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Matches(@"^\d+\.\d+", result.StandardOutput);
    }

    [Fact]
    public async Task Cancelling_while_the_input_is_being_written_throws_and_does_not_hang()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProcessRunner.RunAsync(
            "dotnet", ["--help"], null, TimeSpan.FromSeconds(60), cancelled.Token, standardInput: new string('x', 32 * 1024 * 1024)))
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Output_within_the_stdout_limit_is_captured_whole()
    {
        var result = await ProcessRunner.RunAsync("dotnet", ["--version"], null, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken, maxStdoutChars: 1024);

        Assert.False(result.OutputLimitExceeded);
        Assert.Equal(0, result.ExitCode);
        Assert.Matches(@"^\d+\.\d+", result.StandardOutput);
    }
}
