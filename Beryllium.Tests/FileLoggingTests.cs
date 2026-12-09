using Beryllium.Logging;
using Beryllium.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Beryllium.Tests;

public sealed class FileLoggingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beryllium-logs-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Relative_directory_is_resolved_against_the_base_directory() =>
        Assert.Equal(@"C:\Services\Beryllium\logs",
            FileLogging.ResolveDirectory(new FileLoggingOptions { Directory = "logs" }, @"C:\Services\Beryllium"));

    [Fact]
    public void Absolute_directory_and_environment_variables_are_kept()
    {
        Assert.Equal(@"D:\Logs", FileLogging.ResolveDirectory(new FileLoggingOptions { Directory = @"D:\Logs" }, @"C:\Services"));

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        Assert.Equal(Path.Combine(programData, "Beryllium"),
            FileLogging.ResolveDirectory(new FileLoggingOptions { Directory = @"%ProgramData%\Beryllium" }, @"C:\Services"));
    }

    [Fact]
    public void Logger_creates_the_folder_and_writes_a_dated_file()
    {
        var options = new FileLoggingOptions { Directory = Path.Combine("nested", "logs") };

        using (var logger = FileLogging.CreateLogger(options, _root, writeToConsole: false))
            logger.Information("[{Filter}] hello", "users");

        var file = Assert.Single(Directory.GetFiles(Path.Combine(_root, "nested", "logs")));
        Assert.Matches(@"beryllium-\d{8}\.log$", file);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[INF\] \[users\] hello", File.ReadAllText(file));
    }

    [Fact]
    public void Without_rolling_the_file_is_plain_beryllium_log()
    {
        using (var logger = FileLogging.CreateLogger(new FileLoggingOptions { Directory = _root, RollingInterval = Serilog.RollingInterval.Infinite }, _root, writeToConsole: false))
            logger.Information("hello");

        Assert.Equal(Path.Combine(_root, "beryllium.log"), Assert.Single(Directory.GetFiles(_root)));
    }

    [Fact]
    public void Framework_sources_never_log_below_the_configured_minimum_level()
    {
        using (var logger = FileLogging.CreateLogger(new FileLoggingOptions { Directory = _root, MinimumLevel = Serilog.Events.LogEventLevel.Error }, _root, writeToConsole: false))
        {
            logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Microsoft.Hosting.Lifetime").Information("Application started.");
            logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Microsoft.Hosting.Lifetime").Error("lifetime error");
            logger.Warning("own warning");
            logger.Error("own error");
        }

        var text = File.ReadAllText(Assert.Single(Directory.GetFiles(_root)));
        Assert.DoesNotContain("Application started.", text);
        Assert.DoesNotContain("own warning", text);
        Assert.Contains("lifetime error", text);
        Assert.Contains("own error", text);
    }

    [Fact]
    public void Framework_sources_stay_quiet_at_a_low_minimum_level()
    {
        using (var logger = FileLogging.CreateLogger(new FileLoggingOptions { Directory = _root, MinimumLevel = Serilog.Events.LogEventLevel.Debug }, _root, writeToConsole: false))
        {
            logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Microsoft.Extensions.Hosting.Internal.Host").Debug("Hosting starting");
            logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Microsoft.Hosting.Lifetime").Information("Application started.");
            logger.Debug("own debug");
        }

        var text = File.ReadAllText(Assert.Single(Directory.GetFiles(_root)));
        Assert.DoesNotContain("Hosting starting", text);
        Assert.Contains("Application started.", text);
        Assert.Contains("own debug", text);
    }

    [Fact]
    public void Logging_goes_to_the_file_only()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = Path.GetTempPath() });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["FileLogging:Directory"] = _root });

        using (var logger = builder.AddBerylliumLogging(_root))
        using (var host = builder.Build())
            host.Services.GetRequiredService<ILogger<FileLoggingTests>>().LogWarning("through the host");

        Assert.Contains("[WRN] through the host", File.ReadAllText(Assert.Single(Directory.GetFiles(_root))));
        Assert.DoesNotContain(builder.Services, d => d.ImplementationType?.Name == "EventLogLoggerProvider");
    }

    [Fact]
    public void A_logging_value_that_cannot_be_read_names_the_section()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = Path.GetTempPath() });
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["FileLogging:MinimumLevel"] = "Info", ["FileLogging:Directory"] = _root });

        var ex = Assert.Throws<InvalidOperationException>(() => builder.AddBerylliumLogging(_root));

        Assert.StartsWith("The FileLogging settings are invalid, so no log file could be started:", ex.Message);
        Assert.Contains("MinimumLevel", ex.Message);
        Assert.False(Directory.Exists(_root) && Directory.GetFiles(_root).Length > 0);
    }

    [Fact]
    public void Invalid_settings_throw()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            FileLogging.CreateLogger(new FileLoggingOptions { Directory = _root, RetainedFileCount = 0 }, _root, writeToConsole: false));

        Assert.Contains("RetainedFileCount", ex.Message);
    }

    [Fact]
    public void Unwritable_folder_throws_a_clear_error()
    {
        // A file where the folder should be makes the folder impossible to create.
        Directory.CreateDirectory(_root);
        var blocker = Path.Combine(_root, "blocked");
        File.WriteAllText(blocker, "");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            FileLogging.CreateLogger(new FileLoggingOptions { Directory = blocker }, _root, writeToConsole: false));

        Assert.Contains("can't be written", ex.Message);
    }
}
