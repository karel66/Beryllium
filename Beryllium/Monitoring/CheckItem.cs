namespace Beryllium.Monitoring
{
    /// <summary>An event waiting for the filter check of one filter.</summary>
    internal sealed record CheckItem(FilterGroup Group, PendingEvent Event)
    {
        /// <summary>Place in the order events reached the check stage, so leftovers of all checkers are saved in that order.</summary>
        public long Order { get; init; }

        /// <summary>A rename checked on another checker than its new DN's: completed once it is delivered or discarded.</summary>
        public TaskCompletionSource? Done { get; init; }

        /// <summary>
        /// Not an event but a place held on the new DN's checker for a rename checked on <see cref="Holder"/>: the
        /// entry's later events wait here until <see cref="Hold"/> completes.
        /// </summary>
        public Task? Hold { get; init; }

        /// <summary>The checker that has the rename <see cref="Hold"/> waits for.</summary>
        public FilterChecker? Holder { get; init; }
    }
}