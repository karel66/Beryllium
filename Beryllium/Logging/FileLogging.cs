using Beryllium.Options;

using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Beryllium.Logging;

/// <summary>Writes the service's log to rolling text files instead of the Windows Event Log (wired up by <see cref="Startup.ConfigureLogging"/>).</summary>
public static class FileLogging
{
    public const string FileNamePrefix = "beryllium-";
    public const string OutputTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}";

    /// <summary>
    /// File path pattern for Serilog: it inserts the date before ".log" (beryllium-20261209.log). With no rolling
    /// there is no date, so the file is plain beryllium.log rather than "beryllium-.log".
    /// </summary>
    public static string FileName(RollingInterval interval) =>
        interval == RollingInterval.Infinite ? "beryllium.log" : FileNamePrefix + ".log";

    public static string ResolveDirectory(FileLoggingOptions options, string baseDirectory) =>
        Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.Directory.Trim()), baseDirectory);

    /// <summary>
    /// Creates the file logger. Throws if the settings are invalid or the folder can't be written, so the service
    /// fails to start instead of running without logs.
    /// </summary>
    public static Logger CreateLogger(FileLoggingOptions options, string baseDirectory, bool writeToConsole)
    {
        var errors = options.Validate();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", errors));
        }

        var directory = ResolveDirectory(options, baseDirectory);
        EnsureWritable(directory);

        var config = new LoggerConfiguration()
            .MinimumLevel.Is(options.MinimumLevel)
            // Overrides only quiet framework sources; they never go below the configured minimum level.
            .MinimumLevel.Override("Microsoft", AtLeast(options.MinimumLevel, LogEventLevel.Warning))
            .MinimumLevel.Override("Microsoft.Hosting.Lifetime", AtLeast(options.MinimumLevel, LogEventLevel.Information))
            .WriteTo.File(
                Path.Combine(directory, FileName(options.RollingInterval)),
                rollingInterval: options.RollingInterval,
                retainedFileCountLimit: options.RetainedFileCount,
                fileSizeLimitBytes: options.FileSizeLimitMB * 1024L * 1024L,
                rollOnFileSizeLimit: true,
                outputTemplate: OutputTemplate);

        if (writeToConsole)
        {
            config.WriteTo.Console(outputTemplate: OutputTemplate);
        }

        return config.CreateLogger();
    }

    private static LogEventLevel AtLeast(LogEventLevel a, LogEventLevel b) => a > b ? a : b;

    private static void EnsureWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Log folder '{directory}' can't be written. Check that it exists or can be created, and that the service account has write access. {ex.Message}", ex);
        }
    }
}