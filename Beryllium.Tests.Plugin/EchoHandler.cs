using Beryllium.API;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Beryllium.Tests.Plugin
{
    /// <summary>
    /// Replaces the <c>description</c> of the changed entry with the filter's <c>Reply</c> setting, with <c>{dn}</c> replaced by the change's DN, or returns nothing without one;
    /// throws <see cref="TransientHandlerException"/> for a DN starting with <c>cn=busy</c>.
    /// </summary>
    public sealed class EchoHandler(IConfigurationSection settings, ILogger<EchoHandler> logger) : IDirectoryChangeHandler, IDisposable
    {
        /// <summary>Instances disposed so far, across the load context.</summary>
        public static int Disposed { get; private set; }

        public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            logger.LogInformation("Echo {Dn}", change.Dn);
            if (change.Dn.StartsWith("cn=busy", StringComparison.OrdinalIgnoreCase))
            {
                throw new TransientHandlerException("busy", TimeSpan.FromSeconds(2));
            }
            if (settings["Reply"] is not { } reply)
            {
                return Task.FromResult<HandlerResponse?>(null);
            }
            string description = reply.Replace("{dn}", change.Dn, StringComparison.Ordinal);
            return Task.FromResult<HandlerResponse?>(new HandlerResponse(new ModifyEntry(change.Dn, [AttributeModification.Replace("description", description)])));
        }

        public void Dispose() => Disposed++;
    }
}