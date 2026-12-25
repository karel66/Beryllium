namespace Beryllium.API
{
    /// <summary>
    /// One eDirectory event, reported as it arrived. A single LDAP operation usually produces several of
    /// these (for example a replace gives one Removed change per old value, one for the attribute and one
    /// Added change per new value).
    /// </summary>
    /// <param name="FilterName">The <c>Name</c> of the filter that reports the change.</param>
    /// <param name="ChangeType">What happened to the entry.</param>
    /// <param name="Dn">The entry's DN, the new one after a rename or move.</param>
    /// <param name="PreviousDn">The DN before a rename or move; otherwise null.</param>
    /// <param name="DetectedAt">When the service received the event.</param>
    /// <param name="AttributeChanges">The value added or removed, for a <see cref="DirectoryChangeType.Modify"/>; otherwise empty.</param>
    public sealed record DirectoryChangeEvent(
        string FilterName,
        DirectoryChangeType ChangeType,
        string Dn,
        string? PreviousDn,
        DateTimeOffset DetectedAt,
        IReadOnlyList<AttributeChange> AttributeChanges)
    {
        /// <summary>The eDirectory event type name (AddValue, RenameEntry, ...).</summary>
        public string EventType { get; init; } = "";

        /// <summary>
        /// Unique id of this change for its filter, the same when the change is handled again after a restart
        /// (see <see cref="Replayed"/>). Use it, not <see cref="EventId"/>, to recognise repeats.
        /// </summary>
        public required Guid DeliveryId { get; init; }

        /// <summary>
        /// DS timestamp (seconds.replica.event) of the event. Not unique: DeleteValue, RenameEntry and MoveSourceEntry carry
        /// the timestamp of the value or entry being changed, which an earlier event may have carried too.
        /// </summary>
        public string? EventId { get; init; }

        /// <summary>
        /// When eDirectory recorded the event. Note: on DeleteValue, RenameEntry and MoveSourceEntry events this is the
        /// timestamp of the value or entry being changed (when it was created), not of the change itself.
        /// </summary>
        public DateTimeOffset? EventTime { get; init; }

        /// <summary>
        /// When the change was made, as far as known: <see cref="EventTime"/> for events that carry the time of the change,
        /// otherwise (DeleteValue, RenameEntry, MoveSourceEntry, or no timestamp) <see cref="DetectedAt"/>.
        /// </summary>
        public DateTimeOffset ChangeTime { get; init; }

        /// <summary>DN of the account that made the change.</summary>
        public string? Perpetrator { get; init; }

        /// <summary>eDirectory base class of the object, as reported in the event.</summary>
        public string? ObjectClass { get; init; }

        /// <summary>LDAP syntax OID of the attribute, for value events.</summary>
        public string? Syntax { get; init; }

        /// <summary>
        /// The event was queued before a restart (or a crash) and read back from the service's pending events (pending.db), or a
        /// pause of the handlers interrupted its handling. If the handler was running for it then, it has seen the event before.
        /// </summary>
        public bool Replayed { get; init; }
    }
}