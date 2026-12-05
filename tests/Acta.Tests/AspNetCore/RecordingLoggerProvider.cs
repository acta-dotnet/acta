using Microsoft.Extensions.Logging;

namespace Acta.Tests.AspNetCore;

/// <summary>Keeps every line the hosts it is added to write: its category, its level and its message.</summary>
internal sealed class RecordingLoggerProvider : ILoggerProvider
{
    private readonly List<(string Category, LogLevel Level, string Message)> _entries = [];

    public IReadOnlyList<(string Category, LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (_entries)
            {
                return [.. _entries];
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, this);

    public void Dispose() { }

    private void Record(string category, LogLevel level, string message)
    {
        lock (_entries)
        {
            _entries.Add((category, level, message));
        }
    }

    private sealed class RecordingLogger(string category, RecordingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => owner.Record(category, logLevel, formatter(state, exception));
    }
}
