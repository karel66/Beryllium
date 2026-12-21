using Microsoft.Extensions.Logging;

namespace Beryllium.Tests.Doubles
{
    /// <summary>Keeps every line logged, and passes it on to <paramref name="next"/>, if any. It may be used from several threads.</summary>
    internal sealed class RecordingLogger<T>(ILogger<T>? next = null) : ILogger<T>
    {
        private readonly List<LogLine> _lines = [];

        public List<LogLine> Lines
        {
            get
            {
                lock (this._lines)
                {
                    return [.. this._lines];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            object? filter = state is IReadOnlyList<KeyValuePair<string, object?>> properties
                ? properties.FirstOrDefault(static p => p.Key == Logging.FileLogging.FilterProperty).Value
                : null;
            lock (this._lines)
            {
                this._lines.Add(new LogLine(logLevel, formatter(state, exception), filter, exception));
            }
            next?.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}