namespace Beryllium.Options
{
    /// <summary>
    /// Export of the <c>Beryllium</c> meter (<see cref="Diagnostics.BerylliumMetrics"/>) with OpenTelemetry (section
    /// <c>Beryllium:Metrics</c>). The meter is always there for dotnet-counters and dotnet-monitor; these settings only
    /// add a push to an OTLP endpoint (an OpenTelemetry Collector, or a backend that takes OTLP).
    /// </summary>
    public sealed class MetricsOptions
    {
        /// <summary>Path an OTLP/HTTP collector takes metrics on; added when the endpoint has no path.</summary>
        public const string HttpMetricsPath = "/v1/metrics";

        /// <summary>Longest <see cref="ExportIntervalSeconds"/> accepted (one day).</summary>
        public const int MaxExportIntervalSeconds = 86_400;

        /// <summary>
        /// OTLP endpoint to push metrics to, e.g. <c>http://collector:4317</c> (gRPC) or <c>http://collector:4318</c> (HTTP;
        /// <c>/v1/metrics</c> is added when no path is given). Empty = no export. Headers such as an API key go in the
        /// standard <c>OTEL_EXPORTER_OTLP_HEADERS</c> environment variable, not here.
        /// </summary>
        public string? OtlpEndpoint { get; set; }

        /// <summary><c>Grpc</c> (default) or <c>HttpProtobuf</c>, either case. Read as text so a wrong value is reported
        /// with the other settings problems instead of failing the configuration binding.</summary>
        public string OtlpProtocol { get; set; } = "Grpc";

        /// <summary>How often metrics are pushed, 1 to <see cref="MaxExportIntervalSeconds"/>.</summary>
        public int ExportIntervalSeconds { get; set; } = 60;

        /// <summary>True for <c>HttpProtobuf</c>, false for <c>Grpc</c> (or a value <see cref="Problems"/> refuses).</summary>
        public bool UsesHttp => string.Equals(this.OtlpProtocol?.Trim(), "HttpProtobuf", StringComparison.OrdinalIgnoreCase);

        /// <summary>The endpoint the exporter is given: for HTTP, with <see cref="HttpMetricsPath"/> when it has no path.</summary>
        public Uri EffectiveEndpoint()
        {
            Uri uri = new(this.OtlpEndpoint!.Trim());
            return this.UsesHttp && uri.AbsolutePath == "/" ? new Uri(uri, HttpMetricsPath) : uri;
        }

        /// <summary>Why the settings cannot be used; empty when they can, and when no endpoint is set.</summary>
        public IEnumerable<string> Problems()
        {
            if (string.IsNullOrWhiteSpace(this.OtlpEndpoint))
            {
                yield break;
            }

            if (!Uri.TryCreate(this.OtlpEndpoint.Trim(), UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            {
                yield return "OtlpEndpoint must be an absolute http:// or https:// URL.";
            }

            if (!this.UsesHttp && !string.Equals(this.OtlpProtocol?.Trim(), "Grpc", StringComparison.OrdinalIgnoreCase))
            {
                yield return $"OtlpProtocol must be Grpc or HttpProtobuf (it is \"{this.OtlpProtocol}\").";
            }

            if (this.ExportIntervalSeconds is < 1 or > MaxExportIntervalSeconds)
            {
                yield return $"ExportIntervalSeconds must be between 1 and {MaxExportIntervalSeconds} (it is {this.ExportIntervalSeconds}).";
            }
        }
    }
}