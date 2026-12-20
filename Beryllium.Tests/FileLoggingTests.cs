using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Logging;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Serilog.Core;
using Serilog.Extensions.Logging;

namespace Beryllium.Tests
{
    public sealed class FileLoggingTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "beryllium-logs-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(this._root))
            {
                Directory.Delete(this._root, recursive: true);
            }
        }

        [Fact]
        public void Relative_directory_is_resolved_against_the_base_directory() =>
            Assert.Equal(@"C:\Services\Beryllium\logs",
                FileLogging.ResolveDirectory(new FileLoggingOptions { Directory = "logs" }, @"C:\Services\Beryllium"));

        [Fact]
        public void Absolute_directory_and_environment_variables_are_kept()
        {
            Assert.Equal(@"D:\Logs", FileLogging.ResolveDirectory(new FileLoggingOptions { Directory = @"D:\Logs" }, @"C:\Services"));

            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            Assert.Equal(Path.Combine(programData, "Beryllium"),
                FileLogging.ResolveDirectory(new FileLoggingOptions { Directory = @"%ProgramData%\Beryllium" }, @"C:\Services"));
        }

        [Fact]
        public void Logger_creates_the_folder_and_writes_a_dated_file()
        {
            FileLoggingOptions options = new() { Directory = Path.Combine("nested", "logs") };

            using (Logger logger = FileLogging.CreateLogger(options, this._root, writeToConsole: false))
            {
                logger.Information("[{Filter}] hello", "users");
            }

            string file = Assert.Single(Directory.GetFiles(Path.Combine(this._root, "nested", "logs")));
            Assert.Matches(@"beryllium-\d{8}\.log$", file);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[INF\] \[users\] hello", File.ReadAllText(file));
        }

        [Fact]
        public void Without_rolling_the_file_is_plain_beryllium_log()
        {
            using (Logger logger = FileLogging.CreateLogger(new FileLoggingOptions { Directory = this._root, RollingInterval = Serilog.RollingInterval.Infinite }, this._root, writeToConsole: false))
            {
                logger.Information("hello");
            }

            Assert.Equal(Path.Combine(this._root, "beryllium.log"), Assert.Single(Directory.GetFiles(this._root)));
        }

        [Fact]
        public void Framework_sources_never_log_below_the_configured_minimum_level()
        {
            using (Logger logger = FileLogging.CreateLogger(new FileLoggingOptions { Directory = this._root, MinimumLevel = Serilog.Events.LogEventLevel.Error }, this._root, writeToConsole: false))
            {
                logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Microsoft.Hosting.Lifetime").Information("Application started.");
                logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Microsoft.Hosting.Lifetime").Error("lifetime error");
                logger.Warning("own warning");
                logger.Error("own error");
            }

            string text = File.ReadAllText(Assert.Single(Directory.GetFiles(this._root)));
            Assert.DoesNotContain("Application started.", text);
            Assert.DoesNotContain("own warning", text);
            Assert.Contains("lifetime error", text);
            Assert.Contains("own error", text);
        }

        [Fact]
        public void Framework_sources_stay_quiet_at_a_low_minimum_level()
        {
            using (Logger logger = FileLogging.CreateLogger(new FileLoggingOptions { Directory = this._root, MinimumLevel = Serilog.Events.LogEventLevel.Debug }, this._root, writeToConsole: false))
            {
                logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Microsoft.Extensions.Hosting.Internal.Host").Debug("Hosting starting");
                logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Microsoft.Hosting.Lifetime").Information("Application started.");
                logger.Debug("own debug");
            }

            string text = File.ReadAllText(Assert.Single(Directory.GetFiles(this._root)));
            Assert.DoesNotContain("Hosting starting", text);
            Assert.Contains("Application started.", text);
            Assert.Contains("own debug", text);
        }

        [Fact]
        public void Logging_goes_to_the_file_only()
        {
            Startup? startup = null;
            using (IHost host = Program.CreateHostBuilder(["--FileLogging:Directory=" + this._root], this._root, s => startup = s).Build())
            using (startup!.Logger)
            {
                // Serilog replaces the logger factory; the default providers (console, debug, Event Log) are all gone.
                Assert.IsType<Serilog.Extensions.Logging.SerilogLoggerFactory>(host.Services.GetRequiredService<ILoggerFactory>());
                Assert.Empty(host.Services.GetServices<ILoggerProvider>());
                host.Services.GetRequiredService<ILogger<FileLoggingTests>>().LogWarning("through the host");
            }

            Assert.Contains("[WRN] through the host", File.ReadAllText(Assert.Single(Directory.GetFiles(this._root))));
        }

        [Fact]
        public void A_logging_value_that_cannot_be_read_names_the_section()
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                Program.CreateHostBuilder(["--FileLogging:MinimumLevel=Info", "--FileLogging:Directory=" + this._root], this._root).Build());

            Assert.StartsWith("The FileLogging settings are invalid, so no log file could be started:", ex.Message);
            Assert.Contains("MinimumLevel", ex.Message);
            Assert.False(Directory.Exists(this._root) && Directory.GetFiles(this._root).Length > 0);
        }

        [Fact]
        public void Invalid_settings_throw()
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                FileLogging.CreateLogger(new FileLoggingOptions { Directory = this._root, RetainedFileCount = 0 }, this._root, writeToConsole: false));

            Assert.Contains("RetainedFileCount", ex.Message);
        }

        [Fact]
        public void Unwritable_folder_throws_a_clear_error()
        {
            // A file where the folder should be makes the folder impossible to create.
            Directory.CreateDirectory(this._root);
            string blocker = Path.Combine(this._root, "blocked");
            File.WriteAllText(blocker, "");

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                FileLogging.CreateLogger(new FileLoggingOptions { Directory = blocker }, this._root, writeToConsole: false));

            Assert.Contains("can't be written", ex.Message);
        }

        private Logger WithTraces(params FilterTraceFile[] traces) =>
            FileLogging.CreateLogger(new FileLoggingOptions { Directory = this._root, RollingInterval = Serilog.RollingInterval.Infinite },
                this._root, writeToConsole: false, traces);

        private static string Read(string path)
        {
            // Serilog may still hold the file; read it shared.
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using StreamReader reader = new(stream);
            return reader.ReadToEnd();
        }

        [Fact]
        public void A_filter_trace_file_gets_that_filters_lines_and_the_main_log_keeps_them_too()
        {
            using (Logger logger = this.WithTraces(new FilterTraceFile(0, "users", "users.log"), new FilterTraceFile(1, "groups", @"traces\groups.log")))
            {
                logger.Information("[{Filter}] user line", "users");
                logger.Information("[{Filter}] group line", "groups");
                logger.Information("[{Filter}] other line", "other");
                logger.Information("service line");
            }

            string users = Read(Path.Combine(this._root, "users.log"));
            Assert.Contains("user line", users);
            Assert.DoesNotContain("group line", users);
            Assert.DoesNotContain("other line", users);
            Assert.DoesNotContain("service line", users);
            string groups = Read(Path.Combine(this._root, "traces", "groups.log"));
            Assert.Contains("group line", groups);
            Assert.DoesNotContain("user line", groups);
            string main = Read(Path.Combine(this._root, "beryllium.log"));
            foreach (string line in new[] { "user line", "group line", "other line", "service line" })
            {
                Assert.Contains(line, main);
            }
        }

        [Fact]
        public void A_filter_name_matches_its_trace_file_whatever_the_case()
        {
            using (Logger logger = this.WithTraces(new FilterTraceFile(0, "Users", "users.log")))
            {
                logger.Information("[{Filter}] user line", "users");
            }

            Assert.Contains("user line", Read(Path.Combine(this._root, "users.log")));
        }

        [Fact]
        public async Task The_handlers_own_lines_and_the_change_line_go_to_the_filters_trace_file()
        {
            using (Logger logger = this.WithTraces(new FilterTraceFile(0, "users", "users.log")))
            using (SerilogLoggerFactory factory = new(logger))
            {
                MonitoredSearch filter = new() { Name = "users", BaseDn = "ou=users,o=org" };
                LoggingHandler plugin = new(factory.CreateLogger<LoggingHandler>());
                await using PluginFilterHandler handler = new(filter, plugin, new BerylliumOptions { Filters = [filter] },
                    factory.CreateLogger<PluginFilterHandler>());
                DirectoryChangeEvent change = new("users", DirectoryChangeType.Modify, "cn=jane,ou=users,o=org", null, DateTimeOffset.UnixEpoch, [])
                {
                    EventType = "ModifyEntry",
                    EventId = "1.1.1",
                    DeliveryId = Guid.NewGuid(),
                };

                await handler.HandleAsync(change, TestContext.Current.CancellationToken);
                factory.CreateLogger("Elsewhere").LogInformation("not in a filter");
            }

            string users = Read(Path.Combine(this._root, "users.log"));
            Assert.Contains("cn=jane,ou=users,o=org", users);
            Assert.Contains("the handler's own line", users);
            Assert.DoesNotContain("not in a filter", users);
        }

        [Fact]
        public void Two_filters_cannot_share_a_trace_file()
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                this.WithTraces(new FilterTraceFile(0, "users", "trace.log"), new FilterTraceFile(1, "groups", Path.Combine(this._root, "TRACE.log"))));

            Assert.Contains("Beryllium:Filters:1:TraceFile (filter \"groups\")", ex.Message);
            Assert.Contains("filter \"users\"", ex.Message);
        }

        [Fact]
        public void A_trace_file_cannot_be_the_main_log()
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                this.WithTraces(new FilterTraceFile(2, "users", "beryllium.log")));

            Assert.Contains("Beryllium:Filters:2:TraceFile (filter \"users\")", ex.Message);
            Assert.Contains("main log", ex.Message);
        }

        [Theory]
        [InlineData("users?.log")]
        [InlineData("users:trace.log")]
        [InlineData("<users>.log")]
        [InlineData(@"C:\")]
        [InlineData(@"traces\")]
        [InlineData("traces/")]
        [InlineData(".")]
        [InlineData("existing")]
        public void A_trace_file_that_is_not_a_file_name_names_the_filter(string value)
        {
            // Serilog would swallow the error of opening it, and the service would start without the trace file.
            Directory.CreateDirectory(Path.Combine(this._root, "existing"));

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                this.WithTraces(new FilterTraceFile(3, "users", value)));

            Assert.Contains("Beryllium:Filters:3:TraceFile (filter \"users\")", ex.Message);
        }

        [Fact]
        public void A_trace_file_in_a_folder_that_cannot_be_written_names_the_filter()
        {
            Directory.CreateDirectory(this._root);
            File.WriteAllText(Path.Combine(this._root, "blocked"), "");

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                this.WithTraces(new FilterTraceFile(0, "users", @"blocked\users.log")));

            Assert.Contains("Beryllium:Filters:0:TraceFile (filter \"users\")", ex.Message);
            Assert.Contains("can't be written", ex.Message);
        }

        [Fact]
        public void A_bad_trace_file_is_still_reported_in_the_main_log()
        {
            // The main log settings are fine: the error that stops the service must reach the log file, which is the
            // only place a Windows service start failure is seen.
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{FileLoggingOptions.SectionPath}:Directory"] = this._root,
                [$"{FileLoggingOptions.SectionPath}:RollingInterval"] = "Infinite",
                ["Beryllium:Filters:0:Name"] = "users",
                ["Beryllium:Filters:0:TraceFile"] = "users?.log",
            }).Build();
            Startup startup = new(configuration, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment(), this._root);

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => startup.ConfigureLogging(new ServiceCollection()));

            Assert.Contains("Beryllium:Filters:0:TraceFile (filter \"users\")", ex.Message);
            using (Logger logger = Assert.IsType<Logger>(startup.Logger))
            {
                logger.Fatal(ex, "Beryllium did not start because of an error.");
            }

            Assert.Contains("Beryllium:Filters:0:TraceFile", Read(Path.Combine(this._root, "beryllium.log")));
        }

        [Fact]
        public void Trace_files_are_read_from_the_filter_settings()
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Filters:0:Name"] = "users",
                ["Beryllium:Filters:0:TraceFile"] = "users.log",
                ["Beryllium:Filters:1:Name"] = "groups",
                ["Beryllium:Filters:2:Name"] = "roles",
                ["Beryllium:Filters:2:TraceFile"] = " roles.log ",
            }).Build();

            Assert.Equal([new FilterTraceFile(0, "users", "users.log"), new FilterTraceFile(2, "roles", "roles.log")],
                FilterTraceFile.From(configuration));
        }

        private sealed class LoggingHandler(ILogger<LoggingHandler> logger) : IDirectoryChangeHandler
        {
            public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
            {
                logger.LogInformation("the handler's own line");
                return Task.FromResult<HandlerResponse?>(null);
            }
        }
    }
}