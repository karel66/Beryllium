using Beryllium.Monitoring;

namespace Beryllium.Handlers;

/// <summary>
/// Receives the changes of one filter. Each entry in EDirectory:Filters needs its own handler class named
/// &lt;Name&gt;Handler (for example UsersHandler for the filter "users"; see <see cref="FilterHandlerFactory"/>).
/// A handler is called from its filter's worker thread only, one change at a time, in event order.
/// </summary>
public interface IDirectoryChangeHandler
{
    Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken);
}
