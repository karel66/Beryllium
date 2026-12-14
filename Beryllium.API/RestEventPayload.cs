namespace Beryllium.API
{
    /// <summary>
    /// The JSON body Beryllium's REST handler posts: the change (see <see cref="DirectoryChangeEvent"/> for the fields)
    /// with the name of its filter and the filter's <c>Account</c>. Property names are camelCase, enums are strings and
    /// times ISO 8601. Changing a field here changes what receivers get. The change's EventId, EventTime, Syntax and
    /// DetectedAt are left out: <see cref="ChangeTime"/> is the one time a receiver needs, and <see cref="DeliveryId"/>
    /// identifies the change.
    /// </summary>
    public sealed record RestEventPayload(
        string Filter,
        string? Account,
        Guid DeliveryId,
        DirectoryChangeType ChangeType,
        string EventType,
        string Dn,
        string? PreviousDn,
        IReadOnlyList<AttributeChange> AttributeChanges,
        string? Perpetrator,
        string? ObjectClass,
        DateTimeOffset ChangeTime,
        bool Replayed)
    {
        public static RestEventPayload From(DirectoryChangeEvent change, string? account)
        {
            return new(
                change.SearchName, account, change.DeliveryId, change.ChangeType, change.EventType, change.Dn,
                change.PreviousDn, change.AttributeChanges, change.Perpetrator, change.ObjectClass, change.ChangeTime,
                change.Replayed);
        }
    }
}
