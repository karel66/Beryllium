using System.Threading.Channels;

using Beryllium.API;
using Beryllium.Handlers;

namespace Beryllium.Tests.Integration
{
    /// <summary>Collects every change the monitor reports, so a test can wait for a specific one.</summary>
    internal sealed class CapturingHandler : IFilterHandler
    {
        private readonly Channel<DirectoryChangeEvent> _events = Channel.CreateUnbounded<DirectoryChangeEvent>();
        private readonly List<DirectoryChangeEvent> _seen = [];
        private readonly List<DirectoryChangeEvent> _received = [];

        /// <summary>Every change reported so far, waited for or not.</summary>
        public IReadOnlyList<DirectoryChangeEvent> Received
        {
            get
            {
                lock (this._received)
                {
                    return [.. this._received];
                }
            }
        }

        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            lock (this._received)
            {
                this._received.Add(change);
            }

            this._events.Writer.TryWrite(change);
            return Task.CompletedTask;
        }

        public async Task<DirectoryChangeEvent> WaitForAsync(Func<DirectoryChangeEvent, bool> match, TimeSpan timeout, CancellationToken ct)
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                while (true)
                {
                    DirectoryChangeEvent change = await this._events.Reader.ReadAsync(limit.Token);
                    this._seen.Add(change);
                    if (match(change))
                    {
                        return change;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                string seen = this._seen.Count == 0 ? "none" : string.Join("; ", this._seen.Select(Describe));
                throw new TimeoutException($"No matching change within {timeout.TotalSeconds}s. Changes seen: {seen}.");
            }
        }

        public static string Describe(DirectoryChangeEvent s) =>
            $"{s.ChangeType} {s.Dn}{(s.PreviousDn is null ? "" : $" (from {s.PreviousDn})")} " +
            $"[{string.Join(", ", s.AttributeChanges.Select(a => $"{a.Attribute} {a.Kind} +[{string.Join("|", a.AddedValues)}] -[{string.Join("|", a.RemovedValues)}]"))}] " +
            $"({s.EventType})";
    }
}