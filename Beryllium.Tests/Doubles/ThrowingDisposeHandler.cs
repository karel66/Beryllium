using Beryllium.API;
using Beryllium.Handlers;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A driver handler that fails when it is disposed.</summary>
    internal sealed class ThrowingDisposeHandler : IDriverHandler
    {
        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => throw new InvalidOperationException("dispose failed");
    }
}