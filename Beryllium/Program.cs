using Beryllium.Commands;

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
            if (args is [ProtectCommand.Name, .. var protectArgs])
            {
                System.Environment.ExitCode = ProtectCommand.Run(protectArgs, Console.In, Console.Out, Console.Error, interactive: !Console.IsInputRedirected);
                return;
            }

            if (args is [PendingCommand.Name, .. var pendingArgs])
            {
                System.Environment.ExitCode = PendingCommand.Run(pendingArgs, Console.Out, Console.Error);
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

        /// <summary>
        /// The settings as the service would read them, without starting it. The content root is this exe's folder, as it is
        /// for the service, so the commands (<see cref="ProtectCommand"/>, <see cref="PendingCommand"/>) work from any folder. Under <c>dotnet run</c> (the Development environment) it is
        /// the current folder, the project's, as in <see cref="CreateHostBuilder"/>.
        /// </summary>
        internal static IConfiguration LoadServiceConfiguration()
        {
            bool development = System.Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") == Environments.Development;
            using IHost host = Host.CreateDefaultBuilder()
                .UseContentRoot(development ? Directory.GetCurrentDirectory() : AppContext.BaseDirectory)
                .ConfigureAppConfiguration((context, config) =>
                    AddServerSettings(config, ServerSettingsPath(context.HostingEnvironment.ContentRootPath)))
                .Build();
            IConfiguration configuration = host.Services.GetRequiredService<IConfiguration>();
            return new ConfigurationBuilder().AddInMemoryCollection(configuration.AsEnumerable()).Build(); // outlives the host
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
        public static IHostBuilder CreateHostBuilder(string[] args, string? baseDirectory = null, Action<Startup>? startupCreated = null) =>
            Host.CreateDefaultBuilder(args)
                .UseWindowsService(options => options.ServiceName = ServiceName)
                .ConfigureAppConfiguration((context, config) =>
                    AddServerSettings(config, ServerSettingsPath(context.HostingEnvironment.ContentRootPath)))
                .ConfigureServices((context, services) =>
                {
                    Startup startup = new(context.Configuration, context.HostingEnvironment, baseDirectory ?? AppContext.BaseDirectory);
                    startupCreated?.Invoke(startup);
                    startup.ConfigureServices(services);
                });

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