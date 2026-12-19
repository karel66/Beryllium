using Beryllium.API;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Beryllium.Tests.Plugin
{
    /// <summary>
    /// Returns the filter's <c>Reply</c> setting with <c>{dn}</c> replaced by the change's DN, or nothing without one;
    /// throws <see cref="TransientHandlerException"/> for a DN starting with <c>cn=busy</c>.
    /// </summary>
    public sealed class EchoHandler(IConfigurationSection settings, ILogger<EchoHandler> logger) : IDirectoryChangeHandler, IDisposable
    {
        /// <summary>Instances disposed so far, across the load context.</summary>
        public static int Disposed { get; private set; }

        public Task<string?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            logger.LogInformation("Echo {Dn}", change.Dn);
            if (change.Dn.StartsWith("cn=busy", StringComparison.OrdinalIgnoreCase))
            {
                throw new TransientHandlerException("busy", TimeSpan.FromSeconds(2));
            }
            return Task.FromResult(settings["Reply"]?.Replace("{dn}", change.Dn, StringComparison.Ordinal));
        }

        public void Dispose() => Disposed++;
    }
}