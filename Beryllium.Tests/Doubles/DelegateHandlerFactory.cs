using Beryllium.Handlers;
using Beryllium.Options;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests.Doubles
{
    /// <summary>Gives each filter the handler <paramref name="create"/> makes for it, wrapped as in the service.</summary>
    internal sealed class DelegateHandlerFactory(Func<DriverOptions, IFilterHandler> create) : IFilterHandlerFactory
    {
        /// <summary>Every filter gets <paramref name="handler"/>.</summary>
        public DelegateHandlerFactory(IFilterHandler handler)
            : this(_ => handler)
        {
        }

        /// <summary>Where a handler that fails to dispose is reported.</summary>
        public ILogger Logger { get; init; } = NullLogger.Instance;

        public PausableHandler Create(DriverOptions driver)
        {
            return new PausableHandler(driver.Name, create(driver), this.Logger) { EarlierTimeout = TimeSpan.FromMilliseconds(100) };
        }
    }
}