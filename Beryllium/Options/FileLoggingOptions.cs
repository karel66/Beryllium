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

        public List<string> Validate()
        {
            List<string> errors = [];
            if (string.IsNullOrWhiteSpace(this.Directory))
            {
                errors.Add($"{SectionPath}:Directory is required.");
            }

            if (this.RetainedFileCount < 1)
            {
                errors.Add($"{SectionPath}:RetainedFileCount must be at least 1.");
            }

            if (this.FileSizeLimitMB < 1)
            {
                errors.Add($"{SectionPath}:FileSizeLimitMB must be at least 1.");
            }

            return errors;
        }
    }
}