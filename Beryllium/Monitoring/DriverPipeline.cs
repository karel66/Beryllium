using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// One driver's pipeline: which events it takes (<see cref="Accepts"/>), its handler, which it disposes, and its
    /// delivery workers (lanes, <see cref="DriverOptions.Workers"/>), which share the handler and the driver's events in
    /// pending.db.
    /// Each event goes to the lane chosen by its entry's DN, so changes to one entry are handled one at a time and in
    /// event order, while changes to different entries run in parallel. A rename or move goes to the lane of the new DN,
    /// where the entry's later changes go too; changes still queued under the old DN may run alongside it.
    /// With one lane this is exactly one <see cref="DriverWorker"/>.
    /// </summary>
    internal sealed class DriverPipeline : IQueueGauge, IAsyncDisposable
    {
        private readonly DriverOptions _driver;
        private readonly PausableHandler _handler;
        private readonly EventSpool? _spool;
        private readonly HashSet<string>? _monitored; // null: every attribute
        private readonly HashSet<string>? _classes; // null: every object class
        private readonly DriverWorker[] _workers;

        /// <param name="stop">Cancelled to stop the workers (the service stops).</param>
        /// <param name="spool">Keeps the driver's events on disk until handled (null: in memory only).</param>
        /// <param name="time">For the workers' pauses.</param>
        public DriverPipeline(DriverOptions driver, PausableHandler handler, ILogger logger, CancellationTokenSource stop,
            EventSpool? spool = null, TimeProvider? time = null)
        {
            this.Name = driver.Name;
            this._driver = driver;
            this._handler = handler;
            this._spool = spool;
            this._monitored = driver.Filter.Attributes.Count == 0 || driver.Filter.Attributes.Contains("*")
                ? null
                : new HashSet<string>(driver.Filter.Attributes, StringComparer.OrdinalIgnoreCase);
            this._classes = driver.Filter.ObjectClass.Count == 0 ? null : new HashSet<string>(driver.Filter.ObjectClass, StringComparer.OrdinalIgnoreCase);
            this._workers = [.. Enumerable.Range(0, driver.Workers).Select(lane => new DriverWorker(driver, handler, logger, stop, spool, lane, driver.Workers, time))];
        }

        public string Name { get; }

        /// <summary>The driver's workers, lane 0 first.</summary>
        public IReadOnlyList<DriverWorker> Workers => this._workers;

        /// <summary>Events waiting in memory for delivery, in all workers.</summary>
        public int Pending => this._workers.Sum(static w => w.Pending);

        /// <summary>The driver takes only some object classes (<see cref="FilterOptions.ObjectClass"/>).</summary>
        public bool MatchesOnClass => this._classes is not null;

        /// <summary>
        /// Whether the driver reports a change: <see cref="AcceptsAnyClass"/> and <see cref="TakesClass"/>, all taken from
        /// the event. <paramref name="objectClass"/> is the class the event names for the entry.
        /// </summary>
        public bool Accepts(ClassifiedEvent change, string? objectClass) => TakesClass(objectClass) && AcceptsAnyClass(change);

        /// <summary>
        /// Whether the driver takes entries of a class. eDirectory names none in a ChangePassword event, so a driver with
        /// <see cref="FilterOptions.ObjectClass"/> takes no password changes.
        /// </summary>
        public bool TakesClass(string? objectClass) => this._classes is null || (objectClass is not null && this._classes.Contains(objectClass));

        /// <summary>Whether the driver reports a change if the entry's class is right: base DN and scope, change type and attribute.</summary>
        public bool AcceptsAnyClass(ClassifiedEvent change) =>
            (DN.IsInScope(change.Dn, this._driver.Filter.BaseDn, this._driver.Filter.Scope)
             || (change.PreviousDn is not null && DN.IsInScope(change.PreviousDn, this._driver.Filter.BaseDn, this._driver.Filter.Scope)))
            && this._driver.ChangeTypes.HasFlag(ToFlag(change.ChangeType))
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

        /// <summary>Saves an event the driver takes and queues it on its entry's lane.</summary>
        public void Deliver(PendingEvent e) => this._workers[LaneOf(e.Change.Dn, this._workers.Length)].Post(e);

        /// <summary>
        /// Queues the events an earlier run left in the spool, in the order they were saved, and returns how many there
        /// were. Call before any new event is delivered, so they stay ahead of it.
        /// </summary>
        public int RestorePending()
        {
            if (this._spool is null)
            {
                return 0;
            }

            List<PendingEvent> pending = this._spool.Load();
            foreach (PendingEvent e in pending)
            {
                Deliver(e);
            }

            this._spool.Flush(); // queued on the writer thread: on the lanes once this returns
            return pending.Count;
        }

        /// <summary>Starts the workers.</summary>
        public void Start()
        {
            foreach (DriverWorker worker in this._workers)
            {
                worker.Start();
            }
        }

        /// <summary>No more events; the workers finish the queued ones, unless they are cancelled, and stop.</summary>
        public void Complete()
        {
            foreach (DriverWorker worker in this._workers)
            {
                worker.Complete();
            }
        }

        /// <summary>Completes when every worker has stopped. Never faults.</summary>
        public Task Completion => Task.WhenAll(this._workers.Select(static w => w.Completion));

        /// <summary>
        /// Disposes the workers that have stopped, and the handler. That a worker may still be inside it, and that it may fail,
        /// is seen to by <see cref="PausableHandler"/>.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            foreach (DriverWorker worker in this._workers.Where(static w => !w.IsAlive))
            {
                worker.Dispose();
            }

            await this._handler.DisposeAsync();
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