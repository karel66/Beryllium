using Beryllium.Options;

namespace Beryllium.Handlers;

/// <summary>Creates the handler for a filter.</summary>
public interface IFilterHandlerFactory
{
    IDirectoryChangeHandler Create(MonitoredSearch filter);
}

/// <summary>
/// Gives every filter a <see cref="RestHandler"/>, which sends its changes to the filter's
/// <see cref="MonitoredSearch.Url"/>. One instance per filter lives as long as the monitoring session.
/// </summary>
public sealed class FilterHandlerFactory(IServiceProvider services) : IFilterHandlerFactory
{
    public IDirectoryChangeHandler Create(MonitoredSearch filter) =>
        ActivatorUtilities.CreateInstance<RestHandler>(services, filter);
}
