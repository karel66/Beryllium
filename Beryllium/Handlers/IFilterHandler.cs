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

        /// <summary>
        /// Like <see cref="HandleAsync(DirectoryChangeEvent, CancellationToken)"/>, with the event's write-back checkpoint
        /// (null when the event is not kept on disk). Handlers that write nothing back need not implement it.
        /// </summary>
        Task HandleAsync(DirectoryChangeEvent change, IWriteBackCheckpoint? checkpoint, CancellationToken cancellationToken) =>
            this.HandleAsync(change, cancellationToken);

        /// <summary>What the log calls the handler: the class that does the work, not a wrapper around it.</summary>
        string Name => this.GetType().Name;
    }
}