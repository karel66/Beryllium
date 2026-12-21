namespace Beryllium.Monitoring
{
    /// <summary>
    /// An event waiting for the filter check of one filter; or, when <see cref="IsRenameBarrier"/>, a place in the queue
    /// that holds back an entry's later events until a rename is checked on another checker.
    /// </summary>
    internal sealed record CheckItem(FilterPipeline Pipeline, PendingEvent Event)
    {
        /// <summary>Place in the order events reached the check stage, so leftovers of all checkers are saved in that order.</summary>
        public long ArrivalOrder { get; init; }

        /// <summary>Set on a rename checked on another checker than its new DN's: completed once it is delivered or discarded.</summary>
        public TaskCompletionSource? RenameCheckCompleted { get; init; }

        /// <summary>
        /// Set on a rename barrier, which waits on the new DN's checker for the rename checked on
        /// <see cref="RenameChecker"/>: the entry's later events get past it only once this completes.
        /// </summary>
        public Task? WaitForRenameCheck { get; init; }

        /// <summary>Set on a rename barrier: the old DN's checker, which checks the rename the barrier waits for.</summary>
        public FilterChecker? RenameChecker { get; init; }

        /// <summary>
        /// Not an event to check: a barrier for a rename. It carries the rename's pipeline and event, but only the item on
        /// <see cref="RenameChecker"/> is checked, delivered or saved.
        /// </summary>
        public bool IsRenameBarrier => this.WaitForRenameCheck is not null;
    }
}