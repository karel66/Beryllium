using Beryllium.API;
using Beryllium.Handlers;

namespace Beryllium.Monitoring
{
    /// <summary>An event's write-back kept in its pending.db row (see <see cref="PendingEvent.Records"/>).</summary>
    internal sealed class SpoolCheckpoint : IWriteBackCheckpoint
    {
        private readonly EventSpool _spool;
        private readonly ILogger _logger;
        private PendingEvent _event;

        public SpoolCheckpoint(EventSpool spool, PendingEvent e, ILogger logger)
        {
            this._spool = spool;
            this._logger = logger;
            this._event = e;
            if (e.Records is not { Count: > 0 } saved)
            {
                return;
            }

            try
            {
                this.Records = [.. saved.Select(static r => r.ToRecord())];
                this.CompletedCount = Math.Clamp(e.RecordsDone, 0, saved.Count);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                logger.LogError(ex, "[{Filter}] The records saved for {Type} on {Dn} cannot be read; the handler gets the event again",
                    spool.DriverName, e.TypeName, e.Change.Dn);
            }
        }

        /// <summary>Those read back from disk, or saved by this run: a pause of the handlers may interrupt their write-back.</summary>
        public IReadOnlyList<ChangeRecord>? Records { get; private set; }

        public int CompletedCount { get; private set; }

        public async Task SaveAsync(IReadOnlyList<ChangeRecord> records)
        {
            PendingEvent saved = this._event with { Records = [.. records.Select(SavedRecord.From)], RecordsDone = 0 };
            try
            {
                await this._spool.UpdateAsync(saved);
                this._event = saved;
                this.Records = [.. records];
                this.CompletedCount = 0;
            }
            catch (Exception ex)
            {
                this._logger.LogWarning(ex, "[{Filter}] Cannot save the records for {Type} on {Dn} before writing them back; " +
                    "after a restart the handler gets the event again", this._spool.DriverName, this._event.TypeName, this._event.Change.Dn);
            }
        }

        public void RecordProgress(int completedCount)
        {
            if (this._event.Records is null)
            {
                return; // not saved: nothing to go on from
            }

            this._event = this._event with { RecordsDone = completedCount };
            this.CompletedCount = completedCount;
            this._spool.SaveProgress(this._event, completedCount);
        }
    }
}