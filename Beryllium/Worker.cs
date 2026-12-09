using Beryllium.Monitoring;
using Beryllium.Options;
using Microsoft.Extensions.Options;

namespace Beryllium;

/// <summary>Hosts the eDirectory event monitor. One event stream serves all configured filters.</summary>
public sealed class Worker(EventMonitor monitor, IOptions<EDirectoryOptions> options, ILogger<Worker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        logger.LogInformation("eDirectory monitor starting: {Host}:{Port}, {Count} filter(s)", o.Host, o.Port, o.Filters.Count);
        return monitor.RunAsync(stoppingToken);
    }
}
