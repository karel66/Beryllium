using System.Collections.Concurrent;
using System.Text.Json;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// One filter's events that its handler has not finished yet: its rows in the shared <see cref="SpoolStore"/>,
    /// read back in the order they were saved. An event is saved (committed to disk) before it is queued and removed after
    /// the handler returns, so events queued when the service stops, crashes or loses its connection are handled when the
    /// filter's next worker starts.
    ///
    /// Delivery is at least once: an event whose handler was running when the service stopped is handled again.
    /// </summary>
    internal sealed class EventSpool(SpoolStore store, string filterName) : IDisposable
    {
        private readonly SpoolStore _store = store;
        private readonly bool _ownsStore;
        private readonly ConcurrentDictionary<long, int> _failures = new();

        /// <summary>A spool with a store of its own in <paramref name="directory"/> (one filter; for tests and tools).</summary>
        /// <exception cref="InvalidOperationException">The folder cannot be written, or another process has it open.</exception>
        public EventSpool(string directory, ILogger logger, string filterName = "")
            : this(new SpoolStore(directory, logger), filterName) => this._ownsStore = true;

        public void Dispose()
        {
            if (this._ownsStore)
            {
                this._store.Dispose();
            }
        }

        /// <summary>The filter whose events these are.</summary>
        public string FilterName { get; } = filterName;

        /// <summary>The database file.</summary>
        public string Path => this._store.DatabasePath;

        /// <summary>Events on disk.</summary>
        public int Count => this._store.Count(this.FilterName);

        /// <summary>Saves an event and waits until it is on disk; returns it with its sequence number. Throws IOException on failure.</summary>
        public PendingEvent Add(PendingEvent e)
        {
            long sequence = this._store.Insert(this.FilterName, SpoolStore.Serialize(e));
            return e with { Sequence = sequence };
        }

        /// <summary>
        /// Saves an event without waiting: <paramref name="saved"/> gets it with its sequence number once it is committed,
        /// <paramref name="failed"/> the error if it could not be. Both run on the writer thread, in the order the events
        /// were saved, and must not block.
        /// </summary>
        public void Add(PendingEvent e, Action<PendingEvent> saved, Action<Exception> failed) =>
            this._store.Insert(this.FilterName, SpoolStore.Serialize(e), sequence => saved(e with { Sequence = sequence }), failed);

        /// <summary>Like <see cref="Update(PendingEvent)"/>, then calls <paramref name="saved"/> once committed (or failed).</summary>
        public void Update(PendingEvent e, Action<PendingEvent> saved, Action<Exception> failed) =>
            this._store.Update(e.Sequence, SpoolStore.Serialize(e), () => saved(e), failed);

        /// <summary>
        /// Calls <paramref name="then"/> with <paramref name="e"/> on the writer thread once everything saved or updated
        /// before is committed (or failed), without writing anything, so it keeps its place among their callbacks.
        /// </summary>
        public void AfterCommitted(PendingEvent e, Action<PendingEvent> then) => this._store.AfterCommitted(() => then(e));

        /// <summary>Waits until everything saved, updated or removed so far is committed.</summary>
        public void Flush() => this._store.Flush();

        /// <summary>Rewrites an event already on disk, keeping its place, and waits until it is committed (throws what the commit threw).</summary>
        public Task UpdateAsync(PendingEvent e)
        {
            TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Update(e, _ => done.TrySetResult(), ex => done.TrySetException(ex));
            return done.Task;
        }

        /// <summary>Rewrites an event already on disk, keeping its place. Does not wait for the disk.</summary>
        public PendingEvent Update(PendingEvent e)
        {
            if (e.Sequence > 0)
            {
                this._store.Update(e.Sequence, SpoolStore.Serialize(e));
            }

            return e;
        }

        /// <summary>
        /// Notes that the first <paramref name="done"/> of the event's records are written back. Kept in a row of its own
        /// rather than in the event's, which holds all the records: rewriting it after each record would cost the square
        /// of their number. Does not wait for the disk.
        /// </summary>
        public void SaveProgress(PendingEvent e, int done)
        {
            if (e.Sequence > 0)
            {
                this._store.SaveProgress(e.Sequence, done);
            }
        }

        /// <summary>Forgets an event the handler is done with. Does not wait: if it never reaches the disk, the event is handled again.</summary>
        public void Remove(PendingEvent e)
        {
            if (e.Sequence <= 0)
            {
                return;
            }

            _ = this._failures.TryRemove(e.Sequence, out _);
            this._store.Delete(e.Sequence);
        }

        /// <summary>Moves an event that will not be handled to the poison_events table, with the reason.</summary>
        public void Poison(PendingEvent e, string reason)
        {
            if (e.Sequence <= 0)
            {
                return;
            }

            _ = this._failures.TryRemove(e.Sequence, out _);
            this._store.Poison(e.Sequence, reason);
        }

        /// <summary>Counts a session that an event ended (kept in memory only); returns the count so far.</summary>
        public int IncrementCheckFailureCount(PendingEvent e) => this._failures.AddOrUpdate(e.Sequence, 1, (_, n) => n + 1);

        /// <summary>
        /// The events on disk, oldest first. A row that cannot be read is moved to poison_events, with an error logged, so
        /// it is not retried on every start.
        /// </summary>
        public List<PendingEvent> Load()
        {
            List<PendingEvent> events = [];
            foreach ((long sequence, string body, int? done) in this._store.Load(this.FilterName))
            {
                try
                {
                    PendingEvent e = JsonSerializer.Deserialize<PendingEvent>(body, SpoolStore.Json)
                            ?? throw new JsonException("The row holds null.");
                    if (e.Change is null)
                    {
                        throw new JsonException("The row holds no change.");
                    }

                    events.Add(e with { Sequence = sequence, Replayed = true, RecordsDone = done ?? e.RecordsDone });
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    this._store.Logger.LogError(ex, "[{Filter}] Pending event {Sequence} cannot be read; moved to poison_events", this.FilterName, sequence);
                    this._store.Poison(sequence, $"Cannot be read: {ex.Message}");
                }
            }
            return events;
        }
    }
}