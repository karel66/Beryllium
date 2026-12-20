using Beryllium.API;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Where an event's write-back is kept while it runs, so that after a restart its records are written back without
    /// calling the handler again: the handler may have done work of its own for the event (called another system, updated
    /// a database) that should not be done twice. The workers give one for each event kept in pending.db.
    /// </summary>
    public interface IWriteBackCheckpoint
    {
        /// <summary>Records saved before a restart: write these back without calling the handler. Null: call the handler.</summary>
        IReadOnlyList<ChangeRecord>? Records { get; }

        /// <summary>How many of <see cref="Records"/> were done (applied, or failed for good) when the write-back last waited.</summary>
        int Done { get; }

        /// <summary>
        /// Saves the records the handler returned and waits until they are on disk, before they are written back. Never
        /// throws: records that cannot be saved are still written back (after a restart the handler gets the event again).
        /// </summary>
        Task SaveAsync(IReadOnlyList<ChangeRecord> records);

        /// <summary>
        /// The write-back is about to wait for the server with the first <paramref name="done"/> records done. Saved without
        /// waiting for the disk, so a restart during the wait goes on from there.
        /// </summary>
        void Waiting(int done);
    }
}