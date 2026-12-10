using System.Diagnostics;
using System.Text;

namespace Maiordomus.Agent.Infrastructure;

internal sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut, bool OutputLimitExceeded = false);

/// <summary>
/// Starts a child process without a shell and captures its output. Shared by the Claude runner and
/// the hooks server so both get the same guarantees: arguments go through
/// <see cref="ProcessStartInfo.ArgumentList"/>, Windows batch scripts are refused (see
/// <see cref="CommandResolver"/>) and a timeout or cancellation kills the whole tree.
/// </summary>
internal static class ProcessRunner
{
    /// <summary>
    /// <paramref name="timeout"/> produces <c>TimedOut = true</c>; stdout passing <paramref name="maxStdoutChars"/>
    /// kills the tree and produces <c>OutputLimitExceeded = true</c> (a runaway process must not fill memory
    /// or be relayed as a giant frame); cancelling <paramref name="ct"/> kills
    /// the process and throws <see cref="OperationCanceledException"/>.
    /// <paramref name="stdoutLines"/>, when given, is called with every stdout line as it arrives (on a reader thread; it must
    /// not block); only the lines it returns true for are captured and count toward <paramref name="maxStdoutChars"/>.
    /// </summary>
    /// <exception cref="ShellScriptCommandException"><paramref name="fileName"/> is a Windows batch script.</exception>
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory,
        TimeSpan? timeout,
        CancellationToken ct,
        int? maxCapturedChars = null,
        int? maxStdoutChars = null,
        IReadOnlyDictionary<string, string>? environment = null,
        string? standardInput = null,
        Func<string, bool>? stdoutLines = null)
    {
        // Checked again here, not only when hooks.json is loaded: the file on disk can change, and this
        // is the one place every process start goes through. The resolved path is what gets started.
        var startPath = CommandResolver.Current().ResolveForStart(fileName);
        var startInfo = new ProcessStartInfo(startPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // UTF-8 without a byte order mark: the default follows the console code page, which would mangle chat text.
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        using var process = new Process { StartInfo = startInfo };
        using var overflowCts = new CancellationTokenSource();
        var stdout = new BoundedBuffer(maxCapturedChars, maxStdoutChars, () =>
        {
            try
            {
                overflowCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A late line after the run finished; nothing left to stop.
            }
        });
        var stderr = new BoundedBuffer(maxCapturedChars, killAfterChars: null, onOverflow: null);
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is { } line && (stdoutLines is null || Keep(stdoutLines, line)))
            {
                stdout.AppendLine(line);
            }
        };
        process.ErrorDataReceived += (_, e) => stderr.AppendLine(e.Data);

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = timeout is { } t ? new CancellationTokenSource(t) : new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token, overflowCts.Token);
        try
        {
            // The Claude prompt and the guard probe are fed on stdin, under the same timeout and cancellation as the wait;
            // closing it ends the input and stops tools that would wait for more.
            await WriteInputAsync(process, standardInput, linked.Token);
            await process.WaitForExitAsync(linked.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never leave a child running behind a failure of ours.
            Kill(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return stdout.Overflowed
                ? new ProcessResult(-1, stdout.ToString(), stderr.ToString(), TimedOut: false, OutputLimitExceeded: true)
                : new ProcessResult(-1, stdout.ToString(), stderr.ToString(), TimedOut: true);
        }

        // Flush the asynchronous readers before reading the buffers.
        process.WaitForExit();
        // The process may have exited on its own before the kill landed; the output was still too large.
        return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString(), TimedOut: false, OutputLimitExceeded: stdout.Overflowed);
    }

    /// <summary>
    /// Writes <paramref name="input"/> (if any) and closes stdin. A process that exits without reading all of it (Claude
    /// refusing a missing session, a tool that ignores its input) closes the pipe: that is not a failure of the run, whose exit
    /// code, stdout and stderr still tell what happened, so the broken pipe is swallowed and the caller waits as usual.
    /// </summary>
    private static async Task WriteInputAsync(Process process, string? input, CancellationToken ct)
    {
        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), ct);
            }

            process.StandardInput.Close();
        }
        catch (IOException)
        {
            CloseQuietly(process.StandardInput);
        }
    }

    private static void CloseQuietly(StreamWriter input)
    {
        try
        {
            input.Close();
        }
        catch (IOException)
        {
            // The pipe is already broken; the unwritten rest is dropped with it.
        }
    }

    /// <summary>A filter that throws drops the line: an exception on the reader thread would bring the whole agent down.</summary>
    private static bool Keep(Func<string, bool> filter, string line)
    {
        try
        {
            return filter(line);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
    }

    /// <param name="maxChars">Soft cap: lines past it are dropped, the run continues (hook output).</param>
    /// <param name="killAfterChars">Hard cap: passing it drops the rest and calls <paramref name="onOverflow"/> once.</param>
    private sealed class BoundedBuffer(int? maxChars, int? killAfterChars, Action? onOverflow)
    {
        private readonly StringBuilder _builder = new();
        private readonly Lock _gate = new();
        private bool _overflowed;

        public bool Overflowed
        {
            get
            {
                lock (_gate)
                {
                    return _overflowed;
                }
            }
        }

        public void AppendLine(string? line)
        {
            if (line is null)
            {
                return;
            }

            var overflowedNow = false;
            lock (_gate)
            {
                // Keep a little more than the limit so the caller can tell output was truncated.
                if (_overflowed || (maxChars is { } max && _builder.Length > max))
                {
                    return;
                }

                if (killAfterChars is { } hard && _builder.Length + line.Length + 1 > hard)
                {
                    _overflowed = overflowedNow = true;
                }
                else
                {
                    _builder.Append(line).Append('\n');
                }
            }

            // Outside the lock: the callback cancels the wait, which runs continuations.
            if (overflowedNow)
            {
                onOverflow?.Invoke();
            }
        }

        public override string ToString()
        {
            lock (_gate)
            {
                return _builder.ToString();
            }
        }
    }
}
