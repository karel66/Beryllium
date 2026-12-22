using Beryllium.API;
using Beryllium.Handlers;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A filter handler that fails when it is disposed.</summary>
    internal sealed class ThrowingDisposeHandler : IFilterHandler, IDisposable
    {
        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => Task.CompletedTask;

        public void Dispose() => throw new InvalidOperationException("dispose failed");
    }
}