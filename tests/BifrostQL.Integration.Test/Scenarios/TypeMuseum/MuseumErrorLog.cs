using Microsoft.Extensions.Logging;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>Appends Error-and-above log entries, with their exception, to one file.</summary>
public sealed class MuseumErrorLog(string path) : ILoggerProvider
{
    private readonly object _gate = new();

    public ILogger CreateLogger(string categoryName) => new Writer(this, categoryName);

    public void Dispose()
    {
    }

    private void Append(string text)
    {
        lock (_gate)
            File.AppendAllText(path, text);
    }

    private sealed class Writer(MuseumErrorLog owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            owner.Append($"[{logLevel}] {category}: {formatter(state, exception)}\n{exception}\n\n");
        }
    }
}
