using Microsoft.Extensions.Logging;

namespace Beryllium.Tests.Integration
{
    /// <summary>Writes log lines to the xUnit test output, so live tests show the monitor's own log (including raw events at Debug).</summary>
    internal sealed class TestOutputLogger<T>(ITestOutputHelper? output, LogLevel minimum = LogLevel.Debug) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => output is not null && logLevel >= minimum;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            try
            {
                output!.WriteLine($"[{logLevel}] {formatter(state, exception)}{(exception is null ? "" : " " + exception.Message)}");
            }
            catch (InvalidOperationException)
            {
                // the test has already finished
            }
        }
    }
}