using System.Collections.Concurrent;

using Beryllium.API;
using Beryllium.Handlers;

namespace Beryllium.Tests.Doubles
{
    /// <summary>Holds each change until <see cref="Open"/> is set, then keeps it in <see cref="Handled"/>: a receiver that is down for a while.</summary>
    internal sealed class GatedHandler : IFilterHandler
    {
        public readonly ManualResetEventSlim Open = new(false);
        public readonly ManualResetEventSlim Entered = new(false);
        public readonly ConcurrentQueue<DirectoryChangeEvent> Handled = new();

        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
        {
            this.Entered.Set();
            this.Open.Wait(ct);
            this.Handled.Enqueue(change);
            return Task.CompletedTask;
        }
    }
}