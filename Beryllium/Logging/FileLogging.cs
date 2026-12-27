using Beryllium.Options;

using Serilog;
using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;

namespace Beryllium.Logging
{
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

        /// <summary>The log property that names the driver a line is about; every driver's lines carry it (<c>[{Filter}]</c>).</summary>
        public const string FilterProperty = "Filter";

        /// <summary>
        /// Creates the file logger, plus one trace file per entry of <paramref name="traces"/> that gets a copy of the lines
        /// whose <see cref="FilterProperty"/> is that driver. Throws if the settings are invalid or a folder can't be
        /// written, so the service fails to start instead of running without logs. Two drivers writing one file, or a
        /// driver writing the main log, would have two writers rolling the same file, so those are refused too.
        /// </summary>
        public static Logger CreateLogger(FileLoggingOptions options, string baseDirectory, bool writeToConsole,
            IReadOnlyList<DriverTraceFile>? traces = null)
        {
            List<string> problems = [.. options.Problems()];
            if (problems.Count > 0)
            {
                throw new InvalidOperationException(string.Join(" ", problems));
            }

            string directory = ResolveDirectory(options, baseDirectory);
            EnsureWritable(directory);
            string mainLog = Path.Combine(directory, FileName(options.RollingInterval));
            List<(DriverTraceFile Trace, string Path)> traceFiles = ResolveTraces(traces ?? [], directory, mainLog);

            LoggerConfiguration config = new LoggerConfiguration()
                .MinimumLevel.Is(options.MinimumLevel)
                // Overrides only quiet framework sources; they never go below the configured minimum level.
                .MinimumLevel.Override("Microsoft", AtLeast(options.MinimumLevel, LogEventLevel.Warning))
                .MinimumLevel.Override("Microsoft.Hosting.Lifetime", AtLeast(options.MinimumLevel, LogEventLevel.Information));
            _ = RollingFile(config.WriteTo, mainLog, options);

            foreach ((DriverTraceFile trace, string path) in traceFiles)
            {
                string driverName = trace.DriverName;
                _ = config.WriteTo.Logger(sub => RollingFile(sub.Filter.ByIncludingOnly(e => IsAbout(e, driverName)).WriteTo, path, options));
            }

            if (writeToConsole)
            {
                _ = config.WriteTo.Console(outputTemplate: OutputTemplate);
            }

            return config.CreateLogger();
        }

        /// <summary>The main log and the trace files roll, are kept and are limited in size the same way.</summary>
        private static LoggerConfiguration RollingFile(LoggerSinkConfiguration writeTo, string path, FileLoggingOptions options) =>
            writeTo.File(
                path,
                rollingInterval: options.RollingInterval,
                retainedFileCountLimit: options.RetainedFileCount,
                fileSizeLimitBytes: options.FileSizeLimitMB * 1024L * 1024L,
                rollOnFileSizeLimit: true,
                outputTemplate: OutputTemplate);

        /// <summary>Driver names are unique ignoring case (the settings validation checks it), so they match that way here too.</summary>
        private static bool IsAbout(LogEvent e, string driverName) =>
            e.Properties.TryGetValue(FilterProperty, out LogEventPropertyValue? value)
            && value is ScalarValue { Value: string name }
            && string.Equals(name, driverName, StringComparison.OrdinalIgnoreCase);

        private static List<(DriverTraceFile Trace, string Path)> ResolveTraces(IReadOnlyList<DriverTraceFile> traces, string directory, string mainLog)
        {
            List<(DriverTraceFile Trace, string Path)> resolved = [];
            foreach (DriverTraceFile trace in traces)
            {
                string path;
                try
                {
                    path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(trace.Path.Trim()), directory);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    throw new InvalidOperationException($"{trace.Setting}: \"{trace.Path}\" is not a file path. {ex.Message}", ex);
                }

                // GetFullPath accepts names Windows cannot create, and folders. Serilog would swallow the error of opening
                // such a file, and the service would start without the trace file.
                if (Path.EndsInDirectorySeparator(path)
                    || Path.GetDirectoryName(path) is not { Length: > 0 }
                    || Path.GetFileName(path) is not { Length: > 0 } fileName
                    || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    || Directory.Exists(path))
                {
                    throw new InvalidOperationException(
                        $"{trace.Setting}: \"{trace.Path}\" ({path}) is not a file name; give a file, such as {trace.DriverName}.log.");
                }

                if (string.Equals(path, mainLog, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"{trace.Setting}: {path} is the main log file; give the driver a file of its own.");
                }

                int sameFile = resolved.FindIndex(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
                if (sameFile >= 0)
                {
                    throw new InvalidOperationException($"{trace.Setting}: {path} is already the trace file of driver \"{resolved[sameFile].Trace.DriverName}\"; each driver needs a file of its own.");
                }

                try
                {
                    EnsureWritable(Path.GetDirectoryName(path)!);
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"{trace.Setting}: {ex.Message}", ex.InnerException);
                }

                resolved.Add((trace, path));
            }

            return resolved;
        }

        private static LogEventLevel AtLeast(LogEventLevel a, LogEventLevel b) => a > b ? a : b;

        private static void EnsureWritable(string directory)
        {
            try
            {
                _ = Directory.CreateDirectory(directory);
                string probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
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
}