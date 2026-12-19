using Beryllium.API;

namespace Beryllium.Handlers
{
    /// <summary>
    /// What a filter's workers deliver its changes to. The service uses <see cref="PluginFilterHandler"/> for every filter
    /// (see <see cref="FilterHandlerFactory"/>), around the filter's own <see cref="IDirectoryChangeHandler"/>; the tests
    /// plug in their own. Called from the filter's workers, one change per entry at a time, in that entry's order.
    /// </summary>
    public interface IFilterHandler
    {
        Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken);

        /// <summary>What the log calls the handler: the class that does the work, not a wrapper around it.</summary>
        string Name => this.GetType().Name;
    }
}