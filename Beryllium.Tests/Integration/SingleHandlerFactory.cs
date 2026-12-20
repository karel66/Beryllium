using Beryllium.Handlers;
using Beryllium.Options;

namespace Beryllium.Tests.Integration
{
    /// <summary>Gives every filter the same handler, so a live test can capture what the monitor reports.</summary>
    internal sealed class SingleHandlerFactory(IFilterHandler handler) : IFilterHandlerFactory
    {
        public IFilterHandler Create(MonitoredSearch filter) => handler;
    }
}