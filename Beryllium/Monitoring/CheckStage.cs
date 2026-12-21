namespace Beryllium.Monitoring
{
    /// <summary>
    /// The first stage of the pipeline: <see cref="FilterChecker"/> threads shared by all filters. Each event goes to the
    /// thread chosen by its entry's DN, so an entry's events are checked in event order, whatever the filter. A rename or
    /// move whose old and new DN fall to different threads is checked on the old DN's thread, after the entry's earlier
    /// events, while the new DN's thread holds its place: the entry's later events wait there until the rename is
    /// delivered. (Otherwise a modify of the old DN and the rename that follows it could overtake each other, even with one
    /// delivery worker.)
    /// </summary>
    internal sealed class CheckStage
    {
        private readonly FilterChecker[] _checkers;
        private long _order;

        public CheckStage(IReadOnlyList<FilterChecker> checkers)
        {
            if (checkers.Count == 0)
            {
                throw new ArgumentException("At least one filter checker is needed.", nameof(checkers));
            }

            this._checkers = [.. checkers];
        }

        public IReadOnlyList<FilterChecker> Checkers => this._checkers;

        /// <summary>Queues a new event for the filter check. Waits while the checker's queue is full. Called by one thread.</summary>
        public void Post(FilterGroup group, PendingEvent e) => Queue(group, e, static (c, item) => c.Post(item));

        /// <summary>
        /// Queues an event read back from disk, ahead of new ones; one that passed its check before goes on without a new
        /// one, but in its place. Call before the checkers start.
        /// </summary>
        public void Restore(FilterGroup group, PendingEvent e) => Queue(group, e, static (c, item) => c.Restore(item));

        private void Queue(FilterGroup group, PendingEvent e, Action<FilterChecker, CheckItem> add)
        {
            CheckItem item = new(group, e) { Order = Interlocked.Increment(ref this._order) };
            FilterChecker checker = CheckerOf(e.Change.Dn);
            if (e.Change.PreviousDn is { } previous && CheckerOf(previous) is FilterChecker old && old != checker)
            {
                // The new DN's checker holds the place first, so none of the entry's later events gets past it.
                TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                add(checker, item with { Hold = done.Task, Holder = old });
                add(old, item with { Done = done });
                return;
            }

            add(checker, item);
        }

        /// <summary>
        /// The leftovers of all checkers (<see cref="FilterChecker.TakeLeftovers"/>) in the order the events arrived, so
        /// they are saved, and read back, in that order.
        /// </summary>
        public static List<CheckItem> InOrder(IEnumerable<List<CheckItem>> leftovers) =>
            [.. leftovers.SelectMany(static l => l).OrderBy(static i => i.Order)];

        private FilterChecker CheckerOf(string dn) => this._checkers[FilterGroup.LaneOf(dn, this._checkers.Length)];
    }
}