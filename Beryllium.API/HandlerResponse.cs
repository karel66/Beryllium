namespace Beryllium.API
{
    /// <summary>
    /// What a handler asks Beryllium to write back to eDirectory after a change: a list of change records, applied in
    /// order. The records are checked when they are built, in the handler, so a mistake fails the handler's own call and
    /// nothing is half-applied. The response copies the list, so changing the handler's list afterwards changes nothing.
    /// </summary>
    public sealed class HandlerResponse
    {
        /// <summary>A response that writes nothing.</summary>
        public static HandlerResponse None { get; } = new();

        /// <summary>Creates a response of the given records.</summary>
        /// <exception cref="ArgumentException">A record is null.</exception>
        public HandlerResponse(params ChangeRecord[] records)
            : this((IEnumerable<ChangeRecord>)records)
        {
        }

        /// <summary>Creates a response of the given records.</summary>
        /// <exception cref="ArgumentException">A record is null.</exception>
        public HandlerResponse(IEnumerable<ChangeRecord> records)
        {
            ArgumentNullException.ThrowIfNull(records);
            ChangeRecord[] copy = [.. records];
            foreach (ChangeRecord record in copy)
            {
                if (record is null)
                {
                    throw new ArgumentException("A change record is null.", nameof(records));
                }
            }

            this.Records = copy;
        }

        /// <summary>The records to apply, in order.</summary>
        public IReadOnlyList<ChangeRecord> Records { get; }
    }
}