using Beryllium.API;
using Beryllium.Handlers;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A filter handler that runs <paramref name="handle"/> for each change; without one it does nothing.</summary>
    internal sealed class DelegateHandler(Func<DirectoryChangeEvent, CancellationToken, Task>? handle = null) : IFilterHandler
    {
        private int _calls;

        /// <summary>Changes handed over.</summary>
        public int Calls => Volatile.Read(ref this._calls);

        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
        {
            _ = Interlocked.Increment(ref this._calls);
            return handle?.Invoke(change, ct) ?? Task.CompletedTask;
        }
    }
}