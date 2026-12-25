using Beryllium.API;
using Beryllium.Handlers;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A filter handler that does nothing but tell whether it was disposed.</summary>
    internal sealed class DisposableFilterHandler : IFilterHandler
    {
        public bool Disposed { get; private set; }

        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            this.Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}