using Beryllium.API;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Where an event's write-back is kept while it runs, so that after a restart, or a pause of the handlers, its records are written back without
    /// calling the handler again: the handler may have done work of its own for the event (called another system, updated
    /// a database) that should not be done twice. The workers give one for each event kept in pending.db.
    /// </summary>
    public interface IWriteBackCheckpoint
    {
        /// <summary>Records saved before a restart or a pause: write these back without calling the handler. Null: call the handler.</summary>
        IReadOnlyList<ChangeRecord>? Records { get; }

        /// <summary>How many of <see cref="Records"/> were done (applied, or failed for good) when the write-back stopped.</summary>
        int CompletedCount { get; }

        /// <summary>
        /// Saves the records the handler returned and waits until they are on disk, before they are written back. Never
        /// throws: records that cannot be saved are still written back (after a restart the handler gets the event again).
        /// </summary>
        Task SaveAsync(IReadOnlyList<ChangeRecord> records);

        /// <summary>
        /// The first <paramref name="completedCount"/> records are done. Saved without waiting for the disk (the writer thread commits
        /// it with whatever else is queued, and before closing), so a restart goes on from there: also one that comes while
        /// the next record is under way. Called after every record, so it must be cheap: only the count is written, not
        /// the records.
        /// </summary>
        void RecordProgress(int completedCount);
    }
}