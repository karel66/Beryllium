using Microsoft.Extensions.Logging;

namespace Beryllium.Tests
{
    /// <summary>Keeps every line with the filter it is tagged with (the <c>Filter</c> property, which routes it to the filter's trace file).</summary>
    internal sealed class FilterTagLogger : ILogger<Monitoring.EventMonitor>
    {
        private readonly List<(LogLevel Level, string Message, object? Filter)> _lines = [];

        public List<(LogLevel Level, string Message, object? Filter)> Lines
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
                this._lines.Add((logLevel, formatter(state, exception), filter));
            }
        }
    }
}