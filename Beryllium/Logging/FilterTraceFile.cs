using Beryllium.Options;

namespace Beryllium.Logging
{
    /// <summary>
    /// A driver's own trace file (<see cref="DriverOptions.TraceFile"/>): a copy of every log line tagged with the
    /// driver's name. The log is started before the rest of the settings are bound and validated, so the trace files are
    /// read straight from the configuration; <paramref name="Index"/> is the driver's place in Beryllium:Drivers, which
    /// the error messages name.
    /// </summary>
    public sealed record FilterTraceFile(int Index, string FilterName, string Path)
    {
        /// <summary>The setting this trace file came from, as error messages name it.</summary>
        public string Setting => $"{BerylliumOptions.SectionName}:Drivers:{this.Index}:TraceFile (driver \"{this.FilterName}\")";

        /// <summary>The drivers that name a trace file, in the order of Beryllium:Drivers. Drivers without a name are left to the settings validation.</summary>
        public static List<FilterTraceFile> From(IConfiguration configuration)
        {
            List<FilterTraceFile> traces = [];
            foreach (IConfigurationSection driver in configuration.GetSection($"{BerylliumOptions.SectionName}:Drivers").GetChildren())
            {
                string? name = driver[nameof(DriverOptions.Name)]; // as the log lines carry it (spaces around it are refused)
                string? path = driver[nameof(DriverOptions.TraceFile)]?.Trim();
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(path) && int.TryParse(driver.Key, out int index))
                {
                    traces.Add(new FilterTraceFile(index, name, path));
                }
            }

            return traces;
        }
    }
}