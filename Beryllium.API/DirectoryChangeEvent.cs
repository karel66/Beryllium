namespace Beryllium.API
{
    public enum DirectoryChangeType
    {
        Add,
        Delete,
        Modify,
        ModDn,
        PasswordChange,

        /// <summary>Any other configured eDirectory event type (see <see cref="DirectoryChangeEvent.EventType"/>).</summary>
        Other,
    }

    public enum AttributeChangeKind
    {
        /// <summary>A value was added.</summary>
        Added,

        /// <summary>A value was removed; with no value, the whole attribute was removed.</summary>
        Removed,
    }

    /// <summary>One attribute value added or removed, as carried by the eDirectory event.</summary>
    public sealed record AttributeChange(
        string Attribute,
        AttributeChangeKind Kind,
        IReadOnlyList<string> AddedValues,
        IReadOnlyList<string> RemovedValues);

    /// <summary>
    /// One eDirectory event, reported as it arrived. A single LDAP operation usually produces several of
    /// these (for example a replace gives one Removed change per old value, one for the attribute and one
    /// Added change per new value).
    /// </summary>
    /// <param name="DetectedAt">When the service received the event.</param>
    public sealed record DirectoryChangeEvent(
        string SearchName,
        DirectoryChangeType ChangeType,
        string Dn,
        string? PreviousDn,
        DateTimeOffset DetectedAt,
        IReadOnlyList<AttributeChange> AttributeChanges)
    {
        /// <summary>The eDirectory event type name (AddValue, RenameEntry, ...).</summary>
        public string EventType { get; init; } = "";

        /// <summary>
        /// Unique id of this change for its filter, the same when the change is handled again after a restart or reconnect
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
        /// The event was queued before a restart or reconnect and read back from the service's pending events (pending.db). If the
        /// service stopped while the handler was running for it, the handler has seen it before.
        /// </summary>
        public bool Replayed { get; init; }
    }
}