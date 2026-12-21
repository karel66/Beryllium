using Beryllium.API;
using Beryllium.Handlers;

namespace Beryllium.Tests.Doubles
{
    /// <summary>Holds every change until its token is cancelled.</summary>
    internal sealed class BlockingHandler : IFilterHandler
    {
        public ManualResetEventSlim Entered { get; } = new();

        public async Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
        {
            this.Entered.Set();
            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}