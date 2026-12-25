using Beryllium.API;
using Beryllium.Commands;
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
            _ = ConfigureLogging(services);
            ConfigureBeryllium(services);
        }

        /// <summary>
        /// Replaces all logging providers (including the Event Log one that UseWindowsService adds) with the rolling
        /// file logger; in a console run, lines also go to the console. Throws if the log settings are invalid or the
        /// folder can't be written, so the service fails to start instead of running without logs. When only a filter's
        /// trace file is wrong, <see cref="Logger"/> is still set (to the main log alone) before it throws, so the error
        /// is written to the log file.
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
            bool writeToConsole = !WindowsServiceHelpers.IsWindowsService();
            List<FilterTraceFile> traces = FilterTraceFile.From(this.Configuration);
            try
            {
                this.Logger = FileLogging.CreateLogger(options, baseDirectory, writeToConsole, traces);
            }
            catch (InvalidOperationException) when (traces.Count > 0)
            {
                // A filter's trace file is wrong. Open the main log alone, so that the caller can write this error there:
                // a service that fails to start has no console. If the main log fails too, that error is the one to see.
                this.Logger = FileLogging.CreateLogger(options, baseDirectory, writeToConsole);
                throw;
            }

            _ = services.AddLogging(logging => logging.ClearProviders());
            _ = services.AddSerilog(this.Logger, dispose: false);
            return this.Logger;
        }

        /// <summary>Adds the options (validated at startup), the LDAP connection factory, the handlers and the monitor.</summary>
        public void ConfigureBeryllium(IServiceCollection services)
        {
            _ = services.AddOptions<BerylliumOptions>()
                .Bind(this.Configuration.GetSection(BerylliumOptions.SectionName))
                .ValidateOnStart();
            // One loader for the validation and the filters, so the handler classes checked at startup are the ones used.
            _ = services.AddSingleton<HandlerAssemblyLoader>();
            _ = services.AddSingleton<IValidateOptions<BerylliumOptions>, SettingsValidator>(); // every Beryllium setting

            services.TryAddSingleton(TimeProvider.System);

            ConfigureMetrics(services);

            _ = services.AddSingleton<LdapConnectionFactory>();
            _ = services.AddSingleton<LdapConnectionPool>(); // the WriterAccount's write-back connections, closed at exit
            _ = services.AddSingleton<IDirectoryReader, DirectoryReader>(); // handlers' reads, over the same pool
            _ = services.AddSingleton<IIdGenerator, IdGenerator>(); // handlers' IDs, over the same pool
            _ = services.AddSingleton(sp => sp.GetRequiredService<IOptions<BerylliumOptions>>().Value);
            _ = services.AddSingleton<EventMonitor>();
            _ = services.AddHostedService(static sp => sp.GetRequiredService<EventMonitor>()); // runs until the service stops
            _ = services.AddSingleton<FilterHandlerFactory>(); // every filter -> its assembly's handler
            _ = services.AddSingleton<HandlerControl>(); // which --pause and --resume take away and replace
            _ = services.AddSingleton<IFilterHandlerFactory>(static sp => sp.GetRequiredService<HandlerControl>());

            _ = services.AddHostedService(static sp => new ControlPipeServer(
                sp.GetRequiredService<BerylliumOptions>().EffectivePendingEventsDirectory,
                new Dictionary<string, Func<Task<ControlResult>>>
                {
                    [ControlCommand.PauseName] = sp.GetRequiredService<HandlerControl>().PauseAsync,
                    [ControlCommand.ResumeName] = sp.GetRequiredService<HandlerControl>().ResumeAsync,
                },
                sp.GetRequiredService<ILogger<ControlPipeServer>>()));

            // A stop waits up to 5 s for the event stream to close and 10 s for cancelled workers; keep a margin over that.
            _ = services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(25));

        }

        /// <summary>
        /// The <c>Beryllium</c> meter, always (dotnet-counters and dotnet-monitor read it from the running process), and an
        /// OTLP push when <c>Beryllium:Metrics:OtlpEndpoint</c> is set, whose failures go to the log. Bad metrics settings
        /// fail the settings validation.
        /// </summary>
        private void ConfigureMetrics(IServiceCollection services)
        {
            _ = services.AddMetrics();
            services.TryAddSingleton<BerylliumMetrics>();

            MetricsOptions options = this.Configuration.GetSection($"{BerylliumOptions.SectionName}:Metrics").Get<MetricsOptions>() ?? new();
            if (string.IsNullOrWhiteSpace(options.OtlpEndpoint) || options.Problems().Any())
            {
                return;
            }

            _ = services.AddOpenTelemetry().WithMetrics(metrics => metrics
                .AddMeter(BerylliumMetrics.MeterName, "System.Runtime")
                .AddOtlpExporter((exporter, reader) =>
                {
                    // Set in code, the endpoint is used as given (the SDK adds /v1/metrics only to its environment variable).
                    exporter.Endpoint = options.EffectiveEndpoint();
                    exporter.Protocol = options.UsesHttp ? OtlpExportProtocol.HttpProtobuf : OtlpExportProtocol.Grpc;
                    reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = options.ExportIntervalSeconds * 1000;
                }));
            // The SDK reports a failed export only through its EventSources; this puts it in the service log.
            _ = services.AddHostedService(sp => new TelemetryErrorLog(
                sp.GetRequiredService<ILogger<TelemetryErrorLog>>(), sp.GetRequiredService<TimeProvider>()));
        }
    }
}