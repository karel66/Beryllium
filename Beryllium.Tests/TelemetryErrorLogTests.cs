using System.Diagnostics.Tracing;

using Beryllium.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Beryllium.Tests
{
    public sealed class TelemetryErrorLogTests
    {
        [EventSource(Name = SourceName)]
        private sealed class TestSource : EventSource
        {
            public const string SourceName = "Beryllium-Tests-TelemetryErrorLog";

            [Event(1, Level = EventLevel.Error, Message = "Exporter failed to send data to {0}: {1}")]
            public void ExportFailed(string endpoint, string error) => WriteEvent(1, endpoint, error);

            [Event(2, Level = EventLevel.Informational, Message = "Exported {0} metrics")]
            public void Exported(int count) => WriteEvent(2, count);

            [Event(3, Level = EventLevel.Warning, Message = "Measurements from Instrument '{0}' will be ignored.")]
            public void MetricInstrumentIgnored(string instrument) => WriteEvent(3, instrument);
        }

        private sealed class ListLogger : ILogger
        {
            public List<(LogLevel Level, string Message)> Lines { get; } = [];
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (this.Lines)
                {
                    this.Lines.Add((logLevel, formatter(state, exception)));
                }
            }
        }

        [Fact]
        public void Export_errors_are_logged_once_per_quiet_time_with_the_repeats()
        {
            using TestSource source = new();
            ListLogger logger = new();
            FakeTimeProvider time = new();
            using TelemetryErrorLog log = new(logger, time, TestSource.SourceName);

            source.Exported(3); // informational: not logged
            source.MetricInstrumentIgnored("dns.lookup.duration"); // expected warning: not logged
            source.ExportFailed("http://collector:4318/v1/metrics", "connection refused\r\n   at Some.Stack.Frame()");
            source.ExportFailed("http://collector:4318/v1/metrics", "connection refused");
            source.ExportFailed("http://collector:4318/v1/metrics", "connection refused");
            time.Advance(TelemetryErrorLog.Quiet);
            source.ExportFailed("http://collector:4318/v1/metrics", "connection refused");

            Assert.Collection(logger.Lines,
                l =>
                {
                    Assert.Equal(LogLevel.Error, l.Level);
                    Assert.Equal("OpenTelemetry: Exporter failed to send data to http://collector:4318/v1/metrics: connection refused", l.Message);
                },
                l => Assert.EndsWith("connection refused (and 2 more times in the last 10 minutes)", l.Message));
        }

        [Fact]
        public void The_service_listens_to_the_otlp_exporter()
        {
            Assert.Contains("OpenTelemetry-Exporter-OpenTelemetryProtocol", TelemetryErrorLog.OpenTelemetrySources);
        }
    }
}