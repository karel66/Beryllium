using System.Diagnostics.Tracing;
using System.Globalization;

namespace Beryllium.Diagnostics
{
    /// <summary>
    /// Writes the OpenTelemetry SDK's own warnings and errors (a collector that cannot be reached, a refused export) to the
    /// service log. The SDK reports them only through its EventSources, so without this a wrong or unreachable
    /// <c>Metrics:OtlpEndpoint</c> would go unnoticed. The same problem is logged at most once per <see cref="Quiet"/>,
    /// with the number of repeats since.
    /// </summary>
    internal sealed class TelemetryErrorLog(ILogger logger, TimeProvider time, params string[] sources) : EventListener, IHostedService
    {
        /// <summary>The SDK's EventSources: the OTLP exporter and the core SDK (readers, providers).</summary>
        internal static readonly string[] OpenTelemetrySources = ["OpenTelemetry-Exporter-OpenTelemetryProtocol", "OpenTelemetry-Sdk"];

        /// <summary>
        /// Warnings that are expected and say nothing about the export: the SDK warns once for every instrument of a meter it
        /// does not collect (such as System.Net's), which it documents as safe to ignore.
        /// </summary>
        internal static readonly string[] Ignored = ["MetricInstrumentIgnored"];

        /// <summary>Shortest time between two log lines for the same problem.</summary>
        internal static readonly TimeSpan Quiet = TimeSpan.FromMinutes(10);

        // Field initializers run before the EventListener constructor, which already calls OnEventSourceCreated for the
        // sources that exist, so these must not be assigned in a constructor body.
        private readonly string[] _sources = sources;
        private readonly Dictionary<(string Source, int Id), (long LoggedAt, int Skipped)> _seen = [];

        public TelemetryErrorLog(ILogger<TelemetryErrorLog> logger, TimeProvider time) : this(logger, time, OpenTelemetrySources)
        {
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (this._sources?.Contains(eventSource.Name, StringComparer.Ordinal) == true)
            {
                EnableEvents(eventSource, EventLevel.Warning);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (this._sources is null || e.Level is not (EventLevel.Critical or EventLevel.Error or EventLevel.Warning)
                || Ignored.Contains(e.EventName, StringComparer.Ordinal))
            {
                return;
            }

            (string Name, int EventId) key = (e.EventSource.Name, e.EventId);
            int skipped;
            lock (this._seen)
            {
                long now = time.GetTimestamp();
                if (this._seen.TryGetValue(key, out (long LoggedAt, int Skipped) last) && time.GetElapsedTime(last.LoggedAt, now) < Quiet)
                {
                    this._seen[key] = (last.LoggedAt, last.Skipped + 1);
                    return;
                }
                skipped = last.Skipped;
                this._seen[key] = (now, 0);
            }
            logger.Log(e.Level == EventLevel.Warning ? LogLevel.Warning : LogLevel.Error,
                "OpenTelemetry: {Message}{Repeats}", Format(e),
                skipped > 0 ? $" (and {skipped} more times in the last {Quiet.TotalMinutes:0} minutes)" : "");
        }

        /// <summary>The event's message; only its first line, as the SDK appends whole exceptions with their stack traces.</summary>
        private static string Format(EventWrittenEventArgs e)
        {
            object?[] args = e.Payload?.ToArray() ?? [];
            string text;
            if (string.IsNullOrEmpty(e.Message))
            {
                text = $"{e.EventName}: {string.Join(", ", args)}";
            }
            else
            {
                try { text = string.Format(CultureInfo.InvariantCulture, e.Message, args); }
                catch (FormatException) { text = $"{e.Message} [{string.Join(", ", args)}]"; }
            }
            int end = text.IndexOfAny(['\r', '\n']);
            return end < 0 ? text : text[..end];
        }

        // Created with the host and disposed by it; nothing to start or stop.
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}