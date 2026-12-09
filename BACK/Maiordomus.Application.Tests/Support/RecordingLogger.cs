using Microsoft.Extensions.Logging;

namespace Maiordomus.Application.Tests.Support;

/// <summary>Keeps every formatted log line with its level, so tests can check what is (and is not) logged.</summary>
public sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (_entries)
            {
                return [.. _entries];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var line = formatter(state, exception) + (exception is null ? string.Empty : " | " + exception);
        lock (_entries)
        {
            _entries.Add((logLevel, line));
        }
    }
}
