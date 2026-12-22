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
    internal sealed class EventSpool(SpoolStore store, string filterName)
    {
        private readonly SpoolStore _store = store;

        /// <summary>The filter whose events these are.</summary>
        public string FilterName { get; } = filterName;

        /// <summary>The database file.</summary>
        public string Path => this._store.DatabasePath;

        /// <summary>Events on disk.</summary>
        public int Count => this._store.Count(this.FilterName);

        /// <summary>
        /// Saves an event without waiting: <paramref name="saved"/> gets it with its sequence number once it is committed,
        /// <paramref name="failed"/> the error if it could not be. Both run on the writer thread, in the order the events
        /// were saved, and must not block.
        /// </summary>
        public void Add(PendingEvent e, Action<PendingEvent> saved, Action<Exception> failed) =>
            this._store.Insert(this.FilterName, SpoolStore.Serialize(e), sequence => saved(e with { Sequence = sequence }), failed);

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
            this._store.Update(e.Sequence, SpoolStore.Serialize(e), () => done.TrySetResult(), ex => done.TrySetException(ex));
            return done.Task;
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
            if (e.Sequence > 0)
            {
                this._store.Delete(e.Sequence);
            }
        }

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
                    if (string.IsNullOrEmpty(e.Change?.Dn)) // a DN picks the worker; the serializer leaves out what the row lacks
                    {
                        throw new JsonException("The row holds no change, or one without a DN.");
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