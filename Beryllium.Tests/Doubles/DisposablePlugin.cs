using Beryllium.API;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A handler of a handler assembly that does nothing but tell whether it was disposed.</summary>
    internal sealed class DisposablePlugin : IDirectoryChangeHandler, IDisposable
    {
        public bool Disposed { get; private set; }

        public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.FromResult<HandlerResponse?>(null);

        public void Dispose() => this.Disposed = true;
    }
}