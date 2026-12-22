using System.Security.Cryptography.X509Certificates;
using System.Text;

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

        /// <summary>The command that encrypts a password for Credentials:Password.</summary>
        public const string ProtectCommand = "--protect";

        /// <summary>The command that lists the events waiting in the pending-events database.</summary>
        public const string PendingCommand = "--pending";

        public static void Main(string[] args)
        {
            if (args is [ProtectCommand, .. var protectArgs])
            {
                System.Environment.ExitCode = RunProtect(protectArgs, Console.In, Console.Out, Console.Error, interactive: !Console.IsInputRedirected);
                return;
            }

            if (args is [PendingCommand, .. var pendingArgs])
            {
                System.Environment.ExitCode = RunPending(pendingArgs, Console.Out, Console.Error);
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

        /// <summary>The option of <c>--protect</c> that names a certificate (a thumbprint or a certificate file).</summary>
        public const string CertificateOption = "--certificate";

        /// <summary>
        /// <c>Beryllium.exe --protect [--certificate &lt;thumbprint or .cer file&gt;]...</c>: without <c>--certificate</c>,
        /// encrypts for the certificates in Beryllium:Encryption:Certificates (appsettings.json and the server settings file).
        /// Returns the exit code.
        /// </summary>
        public static int RunProtect(string[] args, TextReader input, TextWriter output, TextWriter error, bool interactive,
            IConfiguration? configuration = null)
        {
            List<string> names = [];
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == CertificateOption && i + 1 < args.Length)
                {
                    names.Add(args[++i]);
                    continue;
                }
                error.WriteLine($"Unknown argument \"{args[i]}\". Usage: Beryllium.exe {ProtectCommand} [{CertificateOption} <thumbprint or .cer file>]...");
                return 2;
            }

            if (names.Count == 0)
            {
                configuration ??= LoadServiceConfiguration();
                EncryptionOptions encryption = new();
                configuration.GetSection($"{Options.BerylliumOptions.SectionName}:Encryption").Bind(encryption);
                names.AddRange(encryption.Certificates.Where(c => !string.IsNullOrWhiteSpace(c)));
            }
            if (names.Count == 0)
            {
                error.WriteLine($"No certificate to encrypt for. Set Beryllium:Encryption:Certificates (thumbprints or .cer files) " +
                                $"in the settings, or pass {CertificateOption} <thumbprint or .cer file>.");
                return 2;
            }

            List<X509Certificate2> certificates = [];
            try
            {
                foreach (string name in names)
                {
                    certificates.Add(Options.ProtectedPassword.LoadCertificate(name));
                }

                return Protect(input, output, error, interactive, certificates);
            }
            catch (InvalidOperationException ex)
            {
                error.WriteLine(ex.Message);
                return 2;
            }
            finally
            {
                certificates.ForEach(c => c.Dispose());
            }
        }

        /// <summary>
        /// <c>Beryllium.exe --pending</c>: events waiting per filter, and events set aside (poison_events), read from the
        /// pending-events database of the configured folder. Works while the service runs. It takes no arguments: any is
        /// refused, never ignored. Returns the exit code.
        /// </summary>
        public static int RunPending(string[] args, TextWriter output, TextWriter error, IConfiguration? configuration = null)
        {
            if (args.Length > 0)
            {
                error.WriteLine($"Unknown argument \"{args[0]}\". Usage: Beryllium.exe {PendingCommand}");
                return 2;
            }

            configuration ??= LoadServiceConfiguration();
            BerylliumOptions options = new();
            configuration.GetSection(Options.BerylliumOptions.SectionName).Bind(options);
            string directory = options.EffectivePendingEventsDirectory;
            try
            {
                Dictionary<string, (int Pending, int Poison)>? counts = Monitoring.SpoolStore.CountsOf(directory);
                if (counts is null)
                {
                    error.WriteLine($"No pending-events database in {directory}.");
                    return 1;
                }
                output.WriteLine($"{System.IO.Path.Combine(directory, Monitoring.SpoolStore.DatabaseName)}");
                output.WriteLine($"{"Filter",-24} {"Pending",8} {"Poison",8}");
                List<string> names = [.. options.Filters.Select(f => f.Name).Union(counts.Keys)];
                foreach (string name in names)
                {
                    (int pending, int poison) = counts.GetValueOrDefault(name);
                    bool configured = options.Filters.Any(f => f.Name == name);
                    output.WriteLine($"{name,-24} {pending,8} {poison,8}{(configured ? "" : "  (not configured)")}");
                }
                return 0;
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
            {
                error.WriteLine($"Cannot read the pending-events database in {directory}: {ex.Message}");
                return 2;
            }
        }

        /// <summary>
        /// The settings as the service would read them, without starting it. The content root is this exe's folder, as it is
        /// for the service, so the commands work from any folder. Under <c>dotnet run</c> (the Development environment) it is
        /// the current folder, the project's, as in <see cref="CreateHostBuilder"/>.
        /// </summary>
        private static IConfiguration LoadServiceConfiguration()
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

        /// <summary>
        /// Reads a password (typed twice without echo, or one line from redirected input) and writes the value for
        /// Credentials:Password, encrypted for <paramref name="certificates"/>. Returns the exit code.
        /// </summary>
        public static int Protect(TextReader input, TextWriter output, TextWriter error, bool interactive,
            IReadOnlyCollection<System.Security.Cryptography.X509Certificates.X509Certificate2> certificates)
        {
            string? password;
            if (interactive)
            {
                error.Write("Password: ");
                password = ReadHidden();
                error.Write("Again: ");
                if (ReadHidden() != password)
                {
                    error.WriteLine("The passwords differ; nothing was written.");
                    return 1;
                }
            }
            else
            {
                // Windows PowerShell starts piped text with a byte-order mark; it is never part of the password.
                password = input.ReadLine()?.TrimStart('\uFEFF');
            }

            if (string.IsNullOrEmpty(password))
            {
                error.WriteLine("No password given; nothing was written.");
                return 1;
            }
            output.WriteLine(Options.ProtectedPassword.Protect(password, certificates));
            if (interactive)
            {
                error.WriteLine("Put this value in Credentials:Password or WriterAccount:Password. Only accounts that can use the private key of " +
                                string.Join(" or ", certificates.Select(Options.ProtectedPassword.Describe)) + " can decrypt it.");
            }

            return 0;
        }

        private static string ReadHidden()
        {
            StringBuilder text = new();
            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    break;
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (text.Length > 0)
                    {
                        text.Length--;
                    }
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    _ = text.Append(key.KeyChar);
                }
            }
            Console.Error.WriteLine();
            return text.ToString();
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