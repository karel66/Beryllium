using Beryllium.Monitoring;

namespace Beryllium.Handlers;

/// <summary>
/// Receives the changes of one filter. The service uses <see cref="RestHandler"/> for every filter (see
/// <see cref="FilterHandlerFactory"/>); the tests plug in their own.
/// A handler is called from its filter's worker thread only, one change at a time, in event order.
/// </summary>
public interface IDirectoryChangeHandler
{
    Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken);
}
