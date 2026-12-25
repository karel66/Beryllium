using Beryllium.Commands;
using Beryllium.Options;

using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Options;

using Serilog.Core;

namespace Beryllium
{
    /// <summary>
    /// Entry point. Runs as a Windows service when started by the SCM, as a console app otherwise.
    /// The services are registered by <see cref="Startup"/>.
    /// </summary>
    public static class Program
    {
        public const string ServiceName = "Beryllium";

        public static void Main(string[] args)
        {
            if (RunCommand(args) is { } exitCode)
            {
                System.Environment.ExitCode = exitCode;
                return;
            }

            Startup? startup = null;
            IHost host;
            try
            {
                // Reads the settings, starts the log file and registers the services (Startup.ConfigureServices).
                host = CreateHostBuilder(args, startupCreated: s => startup = s).Build();
            }
            catch (Exception ex) when (startup?.Logger is not null)
            {
                // Without a logger (bad log settings, log folder not writable) the exception itself is the report.
                using (Logger startedLogger = startup!.Logger!)
                {
                    startedLogger.Fatal(ex, "Beryllium did not start because of an error.");
                }

                throw;
            }

            // A successful Build ran Startup.ConfigureServices, which created the logger.
            using Logger logger = startup!.Logger!; // disposing flushes the last lines to the file
            using (host)
            {
                LogConfigurationNotes(host, logger);

                try
                {
                    host.Run();
                }
                catch (OptionsValidationException ex)
                {
                    // The host has already logged this exception with its stack trace; here just list what to fix.
                    logger.Fatal("Beryllium did not start because the configuration is invalid:{Errors}",
                        string.Concat(ex.Failures.Select(f => System.Environment.NewLine + "  - " + f)));
                    throw;
                }
                catch (Exception ex)
                {
                    logger.Fatal(ex, "Beryllium stopped because of an error.");
                    throw;
                }
            }
        }

        /// <summary>Runs the command <paramref name="args"/> begin with and returns its exit code; null when they name none, so the service is to start.</summary>
        internal static int? RunCommand(string[] args)
        {
            return args switch
            {
                [ProtectCommand.Name, .. string[] rest] => ProtectCommand.Run(rest, Console.In, Console.Out, Console.Error, interactive: !Console.IsInputRedirected),
                [PendingCommand.Name, .. string[] rest] => PendingCommand.Run(rest, Console.Out, Console.Error),
                [ControlCommand.PauseName or ControlCommand.ResumeName, .. string[] rest] => ControlCommand.Run(args[0], rest, Console.Out, Console.Error),
                _ => null,
            };
        }

        /// <summary>
        /// The settings as the service would read them, without starting it, for the commands (<see cref="ProtectCommand"/>,
        /// <see cref="PendingCommand"/>, <see cref="ControlCommand"/>).
        /// </summary>
        /// <param name="contentRoot">Where to look for them (tests; else <see cref="CommandContentRoot"/>).</param>
        /// <exception cref="InvalidOperationException">A settings file cannot be read; the message names it and says why.</exception>
        internal static IConfiguration LoadServiceConfiguration(string? contentRoot = null)
        {
            try
            {
                using IHost host = Host.CreateDefaultBuilder()
                    .UseContentRoot(contentRoot ?? CommandContentRoot(System.Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")))
                    .ConfigureAppConfiguration((context, config) =>
                        AddServerSettings(config, ServerSettingsPath(context.HostingEnvironment.ContentRootPath)))
                    .Build();
                IConfiguration configuration = host.Services.GetRequiredService<IConfiguration>();
                return new ConfigurationBuilder().AddInMemoryCollection(configuration.AsEnumerable()).Build(); // outlives the host
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                throw SettingsSource.Unreadable(ex);
            }
        }

        /// <summary>
        /// Where the commands look for the settings: this exe's folder, as for the service, so that they work from any folder.
        /// Under <c>dotnet run</c> (the Development environment, in any case, as the host compares it) it is the current
        /// folder, the project's, as in <see cref="CreateHostBuilder"/>.
        /// </summary>
        internal static string CommandContentRoot(string? environment)
        {
            return string.Equals(environment, Environments.Development, StringComparison.OrdinalIgnoreCase)
                ? Directory.GetCurrentDirectory()
                : AppContext.BaseDirectory;
        }

        /// <summary>Logs where the settings came from.</summary>
        public static void LogConfigurationNotes(IHost host, Serilog.ILogger logger)
        {
            string serverSettings = ServerSettingsPath(host.Services.GetRequiredService<IHostEnvironment>().ContentRootPath);
            if (File.Exists(serverSettings))
            {
                logger.Information("Server settings read from {Path}", serverSettings);
            }
            else
            {
                logger.Information("No server settings file at {Path}; using appsettings.json only", serverSettings);
            }
        }

        /// <summary>
        /// The server's own settings file, outside the published folder so a new release doesn't overwrite it:
        /// <c>..\config\appsettings.json</c> from the content root (the folder of Beryllium.exe when run as a service).
        /// </summary>
        public static string ServerSettingsPath(string contentRoot) =>
            Path.GetFullPath(Path.Combine(contentRoot, "..", "config", "appsettings.json"));

        /// <summary>
        /// Creates the host: default configuration (appsettings.json, the optional server settings file, user secrets in
        /// Development, environment variables, command line), Windows service support (which also sets the content root
        /// to the exe folder), and the services from <see cref="Startup"/>.
        /// </summary>
        /// <param name="args">Command-line arguments; they override every settings file.</param>
        /// <param name="baseDirectory">Folder a relative log directory is resolved against; defaults to the exe's folder.</param>
        /// <param name="startupCreated">Receives the Startup before it runs, so its logger is reachable if Build fails.</param>
        public static IHostBuilder CreateHostBuilder(string[] args, string? baseDirectory = null, Action<Startup>? startupCreated = null)
        {
            IList<IConfigurationSource> sources = [];
            return Host.CreateDefaultBuilder(args)
                .UseWindowsService(options => options.ServiceName = ServiceName)
                .ConfigureAppConfiguration((context, config) =>
                {
                    AddServerSettings(config, ServerSettingsPath(context.HostingEnvironment.ContentRootPath));
                    // The host would watch appsettings.json and check the settings again at every change, which loads the
                    // handler assemblies: that would lock files an administrator is replacing. Settings are read at the
                    // start, and by --resume.
                    foreach (FileConfigurationSource file in config.Sources.OfType<FileConfigurationSource>())
                    {
                        file.ReloadOnChange = false;
                    }
                    sources = config.Sources;
                })
                .ConfigureServices((context, services) =>
                {
                    _ = services.AddSingleton(new SettingsSource(sources));
                    Startup startup = new(context.Configuration, context.HostingEnvironment, baseDirectory ?? AppContext.BaseDirectory);
                    startupCreated?.Invoke(startup);
                    startup.ConfigureServices(services);
                });
        }

        /// <summary>
        /// Adds the optional server settings file right after the shipped appsettings(.Environment).json, so it overrides
        /// them while user secrets, environment variables and the command line still override it.
        /// </summary>
        private static void AddServerSettings(IConfigurationBuilder config, string path)
        {
            JsonConfigurationSource source = new() { Path = path, Optional = true, ReloadOnChange = false };
            source.ResolveFileProvider(); // an absolute path needs its own file provider
            int index = config.Sources.Count;
            for (int i = config.Sources.Count - 1; i >= 0; i--)
            {
                if (config.Sources[i] is JsonConfigurationSource { Path: { } p } && p.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase))
                {
                    index = i + 1;
                    break;
                }
            }
            config.Sources.Insert(index, source);
        }
    }
}