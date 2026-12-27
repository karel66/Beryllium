using Beryllium.API;

namespace Beryllium.Handlers
{
    /// <summary>
    /// What a driver's workers deliver its changes to. The service uses <see cref="PluginDriverHandler"/> for every driver
    /// (see <see cref="DriverHandlerFactory"/>), around the driver's own <see cref="IDirectoryChangeHandler"/>; the tests
    /// plug in their own. Called from the driver's workers, one change per entry at a time, in that entry's order.
    /// </summary>
    public interface IDriverHandler : IAsyncDisposable
    {
        Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken);

        /// <summary>
        /// Like <see cref="HandleAsync(DirectoryChangeEvent, CancellationToken)"/>, with the event's write-back checkpoint
        /// (null when the event is not kept on disk). Handlers that write nothing back need not implement it.
        /// </summary>
        Task HandleAsync(DirectoryChangeEvent change, IWriteBackCheckpoint? checkpoint, CancellationToken cancellationToken) =>
            HandleAsync(change, cancellationToken);

        /// <summary>What the log calls the handler: the class that does the work, not a wrapper around it.</summary>
        string Name => GetType().Name;

        /// <summary>Handlers with nothing to dispose need not implement it.</summary>
        ValueTask IAsyncDisposable.DisposeAsync() => ValueTask.CompletedTask;
    }
}