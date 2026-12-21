using Beryllium.Options;

namespace Beryllium.Logging
{
    /// <summary>
    /// A filter's own trace file (<see cref="MonitoredSearch.TraceFile"/>): a copy of every log line tagged with the
    /// filter's name. The log is started before the rest of the settings are bound and validated, so the trace files are
    /// read straight from the configuration; <paramref name="Index"/> is the filter's place in Beryllium:Filters, which
    /// the error messages name.
    /// </summary>
    public sealed record FilterTraceFile(int Index, string FilterName, string Path)
    {
        /// <summary>The setting this trace file came from, as error messages name it.</summary>
        public string Setting => $"{BerylliumOptions.SectionName}:Filters:{this.Index}:TraceFile (filter \"{this.FilterName}\")";

        /// <summary>The filters that name a trace file, in the order of Beryllium:Filters. Filters without a name are left to the settings validation.</summary>
        public static List<FilterTraceFile> From(IConfiguration configuration)
        {
            List<FilterTraceFile> traces = [];
            foreach (IConfigurationSection filter in configuration.GetSection($"{BerylliumOptions.SectionName}:Filters").GetChildren())
            {
                string? name = filter[nameof(MonitoredSearch.Name)]; // as the log lines carry it (spaces around it are refused)
                string? path = filter[nameof(MonitoredSearch.TraceFile)]?.Trim();
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(path) && int.TryParse(filter.Key, out int index))
                {
                    traces.Add(new FilterTraceFile(index, name, path));
                }
            }

            return traces;
        }
    }
}