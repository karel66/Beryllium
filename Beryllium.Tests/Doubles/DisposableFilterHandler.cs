using Beryllium.API;
using Beryllium.Handlers;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A filter handler that does nothing but tell whether it was disposed.</summary>
    internal sealed class DisposableFilterHandler : IFilterHandler, IDisposable
    {
        public bool Disposed { get; private set; }

        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => Task.CompletedTask;

        public void Dispose() => this.Disposed = true;
    }
}