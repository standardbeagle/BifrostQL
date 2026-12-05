using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Integration.Test.Infrastructure;

/// <summary>
/// Captures every log line from a <c>BifrostQL.*</c> category, with the innermost exception's
/// type and message appended, so a test can assert what the engine logged (a bulk batch that fell
/// back, a dispatcher pass that failed). Register it as an <see cref="ILoggerProvider"/> singleton.
/// </summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<(string Category, LogLevel Level, string Message)> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, this);
    public void Dispose() { }

    private sealed class Logger(string category, CapturingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => category.StartsWith("BifrostQL", StringComparison.Ordinal);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            var message = formatter(state, exception);
            owner.Lines.Enqueue((category, logLevel,
                exception is null ? message : $"{message} | {exception.GetType().Name}: {Innermost(exception).Message}"));
        }

        private static Exception Innermost(Exception ex) => ex.InnerException is null ? ex : Innermost(ex.InnerException);
    }
}
