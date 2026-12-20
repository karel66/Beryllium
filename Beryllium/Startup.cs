using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Logging;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;

using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;

using Serilog;
using Serilog.Core;

namespace Beryllium
{
    /// <summary>
    /// Registers Beryllium's services, in the style of the classic Startup class. Program creates it from the host's
    /// configuration; the tests use it to build the same host.
    /// </summary>
    /// <param name="configuration">The host configuration (appsettings.json, user secrets, environment, command line).</param>
    /// <param name="environment">The host environment.</param>
    /// <param name="baseDirectory">The folder a relative log <c>Directory</c> is resolved against.</param>
    public sealed class Startup(IConfiguration configuration, IHostEnvironment environment, string baseDirectory)
    {
        public IConfiguration Configuration { get; } = configuration;

        public IHostEnvironment Environment { get; } = environment;

        /// <summary>
        /// The file logger, once <see cref="ConfigureLogging"/> has created it. The caller owns it and disposes it at
        /// exit, which flushes the last lines; until it exists, errors can only go to the console.
        /// </summary>
        public Logger? Logger { get; private set; }

        /// <summary>Starts the log file, then adds Beryllium's services.</summary>
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureLogging(services);
            ConfigureBeryllium(services);
        }

        /// <summary>
        /// Replaces all logging providers (including the Event Log one that UseWindowsService adds) with the rolling
        /// file logger; in a console run, lines also go to the console. Throws if the log settings are invalid or the
        /// folder can't be written, so the service fails to start instead of running without logs.
        /// </summary>
        public Logger ConfigureLogging(IServiceCollection services)
        {
            FileLoggingOptions options;
            try
            {
                options = this.Configuration.GetSection(FileLoggingOptions.SectionPath).Get<FileLoggingOptions>() ?? new();
            }
            catch (InvalidOperationException ex)
            {
                // There is no log file yet, so say exactly which section is wrong.
                throw new InvalidOperationException(
                    $"The {FileLoggingOptions.SectionPath} settings are invalid, so no log file could be started: {ex.Message} {ex.InnerException?.Message}".TrimEnd(), ex);
            }
            this.Logger = FileLogging.CreateLogger(options, baseDirectory, writeToConsole: !WindowsServiceHelpers.IsWindowsService(),
                FilterTraceFile.From(this.Configuration));
            services.AddLogging(logging => logging.ClearProviders());
            services.AddSerilog(this.Logger, dispose: false);
            return this.Logger;
        }

        /// <summary>Adds the options (validated at startup), the LDAP connection factory, the handlers and the monitor.</summary>
        public void ConfigureBeryllium(IServiceCollection services)
        {
            services.AddOptions<BerylliumOptions>()
                .Bind(this.Configuration.GetSection(BerylliumOptions.SectionName))
                .Validate(o => !string.IsNullOrWhiteSpace(o.Host), "Beryllium:Host is required.")
                .Validate(o => o.Filters.Count > 0, "At least one entry in Beryllium:Filters is required.")
                .Validate(o => o.Filters.All(s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.BaseDn)),
                    "Every entry in Beryllium:Filters needs a Name and BaseDn.")
                .Validate(o => o.Filters.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == o.Filters.Count,
                    "Names in Beryllium:Filters must be unique.")
                .Validate(o => o.Filters.All(s => s.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0),
                    "Names in Beryllium:Filters must not contain characters a file name cannot hold (\\ / : * ? \" < > |); they appear in logs, metrics and the --pending listing.")
                .ValidateOnStart();
            // One loader for the validation and the filters, so the handler classes checked at startup are the ones used.
            services.AddSingleton(_ => new HandlerAssemblyLoader(baseDirectory)); // Handlers:Path is relative to the service's folder
            services.AddSingleton<IValidateOptions<BerylliumOptions>, SettingsValidator>(); // passwords, writer account, handler assemblies

            services.TryAddSingleton(TimeProvider.System);

            ConfigureMetrics(services);

            services.AddSingleton<LdapConnectionFactory>();
            services.AddSingleton<LdapConnectionPool>(); // the WriterAccount's write-back connections, closed at exit
            services.AddSingleton(sp => sp.GetRequiredService<IOptions<BerylliumOptions>>().Value);
            services.AddSingleton<EventMonitor>();
            services.AddSingleton<IFilterHandlerFactory, FilterHandlerFactory>(); // every filter -> its assembly's handler

            // A stop waits up to 5 s for the event stream to close and 10 s for cancelled workers; keep a margin over that.
            services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(25));

            services.AddHostedService<Worker>();
        }

        /// <summary>
        /// The <c>Beryllium</c> meter, always (dotnet-counters and dotnet-monitor read it from the running process), and an
        /// OTLP push when <c>Beryllium:Metrics:OtlpEndpoint</c> is set, whose failures go to the log. Bad metrics settings
        /// fail the settings validation.
        /// </summary>
        private void ConfigureMetrics(IServiceCollection services)
        {
            services.AddMetrics();
            services.TryAddSingleton<BerylliumMetrics>();

            MetricsOptions options = this.Configuration.GetSection($"{BerylliumOptions.SectionName}:Metrics").Get<MetricsOptions>() ?? new();
            if (string.IsNullOrWhiteSpace(options.OtlpEndpoint) || options.Problem() is not null)
            {
                return;
            }

            services.AddOpenTelemetry().WithMetrics(metrics => metrics
                .AddMeter(BerylliumMetrics.MeterName, "System.Runtime")
                .AddOtlpExporter((exporter, reader) =>
                {
                    // Set in code, the endpoint is used as given (the SDK adds /v1/metrics only to its environment variable).
                    exporter.Endpoint = options.EffectiveEndpoint();
                    exporter.Protocol = options.UsesHttp ? OtlpExportProtocol.HttpProtobuf : OtlpExportProtocol.Grpc;
                    reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = options.ExportIntervalSeconds * 1000;
                }));
            // The SDK reports a failed export only through its EventSources; this puts it in the service log.
            services.AddHostedService(sp => new TelemetryErrorLog(
                sp.GetRequiredService<ILogger<TelemetryErrorLog>>(), sp.GetRequiredService<TimeProvider>()));
        }
    }
}