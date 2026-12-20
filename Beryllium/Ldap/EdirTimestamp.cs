namespace Beryllium.Ldap
{
    /// <summary>
    /// DS timestamp: seconds since 1970 (UTC), replica number and per-second event counter.
    /// On DeleteValue events this is the timestamp of the value being removed, not of the removal.
    /// </summary>
    public sealed record EdirTimestamp(long Seconds, int ReplicaNumber, int EventCounter)
    {
        public DateTimeOffset Time => DateTimeOffset.FromUnixTimeSeconds(this.Seconds);

        /// <summary>Unique per replica; used as the event ID.</summary>
        public override string ToString() => $"{this.Seconds}.{this.ReplicaNumber}.{this.EventCounter}";
    }
}