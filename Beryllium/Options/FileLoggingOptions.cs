using Serilog;
using Serilog.Events;

namespace Beryllium.Options
{
    /// <summary>Rolling log files (config section FileLogging). The service does not write to the Windows Event Log.</summary>
    public sealed class FileLoggingOptions
    {
        public const string SectionPath = "FileLogging";

        /// <summary>Log folder. Relative paths are taken from the exe folder; environment variables are expanded.</summary>
        public string Directory { get; set; } = "logs";

        public LogEventLevel MinimumLevel { get; set; } = LogEventLevel.Information;

        public RollingInterval RollingInterval { get; set; } = RollingInterval.Day;

        /// <summary>Number of log files kept; older ones are deleted.</summary>
        public int RetainedFileCount { get; set; } = 31;

        /// <summary>A new file is started when the current one reaches this size.</summary>
        public int FileSizeLimitMB { get; set; } = 50;

        /// <summary>Why the settings cannot be used; empty when they can.</summary>
        public IEnumerable<string> Problems()
        {
            if (string.IsNullOrWhiteSpace(this.Directory))
            {
                yield return $"{SectionPath}:Directory is required.";
            }

            if (!Enum.IsDefined(this.MinimumLevel))
            {
                yield return $"{SectionPath}:MinimumLevel: {this.MinimumLevel} is not one of {string.Join(", ", Enum.GetNames<LogEventLevel>())}.";
            }

            if (!Enum.IsDefined(this.RollingInterval))
            {
                yield return $"{SectionPath}:RollingInterval: {this.RollingInterval} is not one of {string.Join(", ", Enum.GetNames<RollingInterval>())}.";
            }

            if (this.RetainedFileCount < 1)
            {
                yield return $"{SectionPath}:RetainedFileCount must be at least 1.";
            }

            if (this.FileSizeLimitMB < 1)
            {
                yield return $"{SectionPath}:FileSizeLimitMB must be at least 1.";
            }
        }
    }
}