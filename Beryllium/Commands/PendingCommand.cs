using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Data.Sqlite;

namespace Beryllium.Commands
{
    /// <summary><c>Beryllium.exe --pending</c>: lists the events waiting in the pending-events database.</summary>
    internal static class PendingCommand
    {
        public const string Name = "--pending";

        /// <summary>
        /// <c>Beryllium.exe --pending</c>: events waiting per filter, and events set aside (poison_events), read from the
        /// pending-events database of the configured folder. Works while the service runs. It takes no arguments: any is
        /// refused, never ignored. Returns the exit code.
        /// </summary>
        public static int Run(string[] args, TextWriter output, TextWriter error, IConfiguration? configuration = null)
        {
            if (args.Length > 0)
            {
                error.WriteLine($"Unknown argument \"{args[0]}\". Usage: Beryllium.exe {Name}");
                return 2;
            }

            configuration ??= Program.LoadServiceConfiguration();
            BerylliumOptions options = new();
            configuration.GetSection(BerylliumOptions.SectionName).Bind(options);
            string directory = options.EffectivePendingEventsDirectory;
            try
            {
                Dictionary<string, (int Pending, int Poison)>? counts = SpoolStore.CountsOf(directory);
                if (counts is null)
                {
                    error.WriteLine($"No pending-events database in {directory}.");
                    return 1;
                }
                output.WriteLine($"{Path.Combine(directory, SpoolStore.DatabaseName)}");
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
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                error.WriteLine($"Cannot read the pending-events database in {directory}: {ex.Message}");
                return 2;
            }
        }
    }
}