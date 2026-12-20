using Beryllium.Options;

namespace Beryllium.Handlers
{
    /// <summary>Creates the handler for a filter.</summary>
    public interface IFilterHandlerFactory
    {
        IFilterHandler Create(MonitoredSearch filter);
    }
}