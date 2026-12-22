using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// One filter's pipeline: which events it takes (<see cref="Accepts"/>) and its delivery workers (lanes,
    /// <see cref="FilterOptions.Workers"/>), which share its handler and its events in pending.db.
    /// Each event goes to the lane chosen by its entry's DN, so changes to one entry are handled one at a time and in
    /// event order, while changes to different entries run in parallel. A rename or move goes to the lane of the new DN,
    /// where the entry's later changes go too; changes still queued under the old DN may run alongside it.
    /// With one lane this is exactly one <see cref="FilterWorker"/>.
    /// </summary>
    internal sealed class FilterPipeline : IQueueGauge
    {
        private readonly FilterOptions _filter;
        private readonly HashSet<string>? _monitored; // null: every attribute
        private readonly HashSet<string>? _classes; // null: every object class
        private readonly FilterWorker[] _workers;

        /// <param name="workers">The filter's workers, lane 0 first; all share the filter, handler and spool.</param>
        public FilterPipeline(FilterOptions filter, IReadOnlyList<FilterWorker> workers, EventSpool? spool)
        {
            if (workers.Count == 0)
            {
                throw new ArgumentException("A filter needs at least one worker.", nameof(workers));
            }

            this.Name = filter.Name;
            this._filter = filter;
            this._monitored = filter.Attributes.Count == 0 || filter.Attributes.Contains("*")
                ? null
                : new HashSet<string>(filter.Attributes, StringComparer.OrdinalIgnoreCase);
            this._classes = filter.ObjectClass.Count == 0 ? null : new HashSet<string>(filter.ObjectClass, StringComparer.OrdinalIgnoreCase);
            this._workers = [.. workers];
            this.Spool = spool;
        }

        public string Name { get; }

        public EventSpool? Spool { get; }

        public IReadOnlyList<FilterWorker> Workers => this._workers;

        /// <summary>Events waiting in memory for delivery, in all workers.</summary>
        public int Pending => this._workers.Sum(static w => w.Pending);

        /// <summary>The filter takes only some object classes (<see cref="FilterOptions.ObjectClass"/>).</summary>
        public bool MatchesOnClass => this._classes is not null;

        /// <summary>
        /// Whether the filter reports a change: <see cref="AcceptsAnyClass"/> and <see cref="TakesClass"/>, all taken from
        /// the event. <paramref name="objectClass"/> is the class the event names for the entry.
        /// </summary>
        public bool Accepts(ClassifiedEvent change, string? objectClass) => TakesClass(objectClass) && AcceptsAnyClass(change);

        /// <summary>
        /// Whether the filter takes entries of a class. eDirectory names none in a ChangePassword event, so a filter with
        /// <see cref="FilterOptions.ObjectClass"/> takes no password changes.
        /// </summary>
        public bool TakesClass(string? objectClass) => this._classes is null || (objectClass is not null && this._classes.Contains(objectClass));

        /// <summary>Whether the filter reports a change if the entry's class is right: base DN and scope, change type and attribute.</summary>
        public bool AcceptsAnyClass(ClassifiedEvent change) =>
            (DN.IsInScope(change.Dn, this._filter.BaseDn, this._filter.Scope)
             || (change.PreviousDn is not null && DN.IsInScope(change.PreviousDn, this._filter.BaseDn, this._filter.Scope)))
            && this._filter.ChangeTypes.HasFlag(ToFlag(change.ChangeType))
            && (change.Attribute is null || this._monitored is null || this._monitored.Contains(change.Attribute.Attribute));

        private static ChangeTypes ToFlag(DirectoryChangeType type) => type switch
        {
            DirectoryChangeType.Add => ChangeTypes.Add,
            DirectoryChangeType.Delete => ChangeTypes.Delete,
            DirectoryChangeType.ModDn => ChangeTypes.ModDn,
            DirectoryChangeType.PasswordChange => ChangeTypes.PasswordChange,
            DirectoryChangeType.Other => ChangeTypes.Other,
            _ => ChangeTypes.Modify,
        };

        /// <summary>Saves an event the filter takes and queues it on its entry's lane.</summary>
        public void Deliver(PendingEvent e) => this._workers[LaneOf(e.Change.Dn, this._workers.Length)].Post(e);

        /// <summary>
        /// Queues the events an earlier run left in the spool, in the order they were saved, and returns how many there
        /// were. Call before any new event is delivered, so they stay ahead of it.
        /// </summary>
        public int RestorePending()
        {
            if (this.Spool is null)
            {
                return 0;
            }

            List<PendingEvent> pending = this.Spool.Load();
            foreach (PendingEvent e in pending)
            {
                Deliver(e);
            }

            this.Spool.Flush(); // queued on the writer thread: on the lanes once this returns
            return pending.Count;
        }

        /// <summary>
        /// The lane for an entry: a hash of its normalized DN that is the same in every run (FNV-1a), so events replayed
        /// after a restart go to the same lane as the entry's new ones.
        /// </summary>
        internal static int LaneOf(string dn, int count)
        {
            if (count <= 1)
            {
                return 0;
            }

            uint hash = 2166136261;
            foreach (char c in DN.Normalize(dn))
            {
                hash = (hash ^ c) * 16777619;
            }
            return (int)(hash % (uint)count);
        }
    }
}