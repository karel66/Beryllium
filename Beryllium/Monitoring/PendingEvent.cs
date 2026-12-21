using System.Text.Json.Serialization;

using Beryllium.API;
using Beryllium.Ldap;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// An event queued for one filter: what the worker needs to check the filter and build the change.
    /// Kept on disk by <see cref="EventSpool"/> until the handler is done with it. The raw value bytes are not kept.
    /// </summary>
    /// <param name="ReceivedAt">When the event reader received the event (reported as DetectedAt).</param>
    internal sealed record PendingEvent(
        int EventType,
        EdirTimestamp? Timestamp,
        string? Perpetrator,
        string? ClassId,
        string? Syntax,
        ClassifiedEvent Change,
        DateTimeOffset ReceivedAt)
    {
        /// <summary>
        /// Identifies this event for this filter, made when the event is queued and saved with it, so a replay after a
        /// restart or reconnect carries the same id. Unlike the eDirectory timestamp it is never shared by two events
        /// (DeleteValue, RenameEntry and MoveSourceEntry carry the timestamp of the value or entry, not of the change).
        /// </summary>
        public Guid DeliveryId { get; init; }

        /// <summary>
        /// The filter check passed: the event only waits for delivery. False for an event saved before it was checked
        /// (the service stopped first); it is checked when read back.
        /// </summary>
        public bool Checked { get; init; }

        /// <summary>
        /// The records the handler returned, saved before they are written back, so that a restart in the middle of the
        /// write-back finishes it without calling the handler again. Null until then, and for records that set a password
        /// attribute (password values are never written to disk).
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<SavedRecord>? Records { get; init; }

        /// <summary>
        /// How many of <see cref="Records"/> were done (applied, or failed for good) when the write-back last reported
        /// progress. Kept on disk in the progress table (<see cref="EventSpool.SaveProgress"/>), not in the event's row,
        /// unless the row is rewritten.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RecordsDone { get; init; }

        /// <summary>Position in the spool (its row number); 0 when the event is not on disk.</summary>
        [JsonIgnore]
        public long Sequence { get; init; }

        /// <summary>
        /// A DeleteValue on an entry the event reader saw deleted moments before (<see cref="DeleteTracker"/>): gone, so the
        /// filter check needs no search. Not saved: one read back from disk is searched, since the entry may exist again.
        /// </summary>
        [JsonIgnore]
        public bool AfterDelete { get; init; }

        /// <summary>Read back from disk: queued in an earlier run of the service.</summary>
        [JsonIgnore]
        public bool Replayed { get; init; }

        [JsonIgnore]
        public string TypeName => Enum.IsDefined(typeof(EdirEventType), this.EventType)
            ? ((EdirEventType)this.EventType).ToString()
            : $"Event{this.EventType}";

        public static PendingEvent From(EdirEvent e, ClassifiedEvent change, DateTimeOffset receivedAt) =>
            new(e.EventType, e.Timestamp, e.Perpetrator, e.ClassId, e.Syntax, change, receivedAt) { DeliveryId = Guid.NewGuid() };
    }
}