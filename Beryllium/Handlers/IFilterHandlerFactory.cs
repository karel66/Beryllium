using Beryllium.Options;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Creates the handler for a filter, in the <see cref="PausableHandler"/> that lets it be replaced and sees to its
    /// disposal, so that the monitor need not know whether a call of it is still under way.
    /// </summary>
    public interface IFilterHandlerFactory
    {
        PausableHandler Create(FilterOptions filter);
    }
}