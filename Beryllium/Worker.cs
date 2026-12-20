using Beryllium.Monitoring;
using Beryllium.Options;

namespace Beryllium
{
    /// <summary>Hosts the eDirectory event monitor. One event stream serves all configured filters.</summary>
    public sealed class Worker(EventMonitor monitor, BerylliumOptions options, ILogger<Worker> logger) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            logger.LogInformation("eDirectory monitor starting: {Host}:{Port}, {Count} filter(s)", options.Host, options.Port, options.Filters.Count);
            return monitor.RunAsync(stoppingToken);
        }
    }
}