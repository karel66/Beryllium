using Beryllium.API;
using Beryllium.Handlers;

namespace Beryllium.Tests.Doubles
{
    /// <summary>Collects every change the monitor reports, so a test can wait for a specific one.</summary>
    internal sealed class CapturingHandler : IFilterHandler
    {
        private readonly List<DirectoryChangeEvent> _received = [];
        private readonly HashSet<int> _taken = []; // places in _received that a wait has returned
        private TaskCompletionSource _more = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
            TaskCompletionSource more;
            lock (this._received)
            {
                this._received.Add(change);
                more = this._more;
                this._more = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            more.SetResult();
            return Task.CompletedTask;
        }

        /// <summary>
        /// The first change that matches and that no wait has returned yet. Those that do not match stay for later waits, so
        /// it does not matter in which order changes arrive; but one an earlier step caused can match a later wait, so give
        /// a predicate that only the step's own change meets, or wait for the earlier one first.
        /// </summary>
        public async Task<DirectoryChangeEvent> WaitForAsync(Func<DirectoryChangeEvent, bool> match, TimeSpan timeout, CancellationToken ct)
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                while (true)
                {
                    Task more;
                    lock (this._received)
                    {
                        for (int i = 0; i < this._received.Count; i++)
                        {
                            if (!this._taken.Contains(i) && match(this._received[i]))
                            {
                                _ = this._taken.Add(i);
                                return this._received[i];
                            }
                        }
                        more = this._more.Task;
                    }
                    await more.WaitAsync(limit.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                IReadOnlyList<DirectoryChangeEvent> received = this.Received;
                string seen = received.Count == 0 ? "none" : string.Join("; ", received.Select(Describe));
                throw new TimeoutException($"No matching change within {timeout.TotalSeconds}s. Changes seen: {seen}.");
            }
        }

        public static string Describe(DirectoryChangeEvent s) =>
            $"{s.ChangeType} {s.Dn}{(s.PreviousDn is null ? "" : $" (from {s.PreviousDn})")} " +
            $"[{string.Join(", ", s.AttributeChanges.Select(a => $"{a.Attribute} {a.Kind} +[{string.Join("|", a.AddedValues)}] -[{string.Join("|", a.RemovedValues)}]"))}] " +
            $"({s.EventType})";
    }
}