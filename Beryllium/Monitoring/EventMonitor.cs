using System.Runtime.ExceptionServices;
using System.Threading.Channels;

using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// Reports eDirectory events as they arrive, one change per event. The only state is the queue of events not
    /// handled yet, kept on disk (see below).
    ///
    /// One event stream serves all filters, in two stages. The reader maps each event to a change once
    /// (<see cref="EventClassifier"/>) and, for every filter whose base DN, scope, attributes and change types match,
    /// queues it for the filter check (<see cref="CheckStage"/>): a few threads shared by all filters, each with one LDAP
    /// connection, check the LDAP filter as events arrive. Events that pass go to the filter's delivery workers
    /// (<see cref="FilterGroup"/>, one by default), which call its handler and hold no LDAP connection, so filters are
    /// delivered in parallel and a slow handler does not hold up the others or make the checks late. Within a filter,
    /// changes to one entry are handled one at a time in event order (with one worker, all changes are); across filters
    /// there is no ordering.
    ///
    /// With <see cref="BerylliumOptions.PersistPendingEvents"/>, every event that passes the check is saved to disk
    /// (<see cref="EventSpool"/>) until its handler has run, and events still waiting for the check when a session ends
    /// are saved unchecked, so events that were queued when the service stopped or the session ended are handled by the
    /// next session, before new ones. eDirectory cannot replay events, though: changes
    /// made while no stream is open (service stopped, connection lost) are not reported. Each reconnect logs the gap.
    /// The host runs it as a hosted service for as long as the service runs.
    /// </summary>
    public sealed class EventMonitor : BackgroundService
    {
        private static readonly TimeSpan WorkerStopTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan WorkerCancelTimeout = TimeSpan.FromSeconds(10);

        private readonly BerylliumOptions _options;
        private readonly LdapConnectionFactory _connectionFactory;
        private readonly IFilterHandlerFactory _handlerFactory;
        private readonly ILogger _logger;
        private readonly TimeProvider _time;
        private readonly BerylliumMetrics? _metrics;
        private readonly HashSet<string> _ignored;
        private readonly HashSet<string> _passwordAttributes;
        private readonly string? _writer; // normalized WriterAccount DN, or null
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DateTimeOffset? _gapStart;
        private readonly List<FilterWorker> _stuck = [];
        private bool _warnedAboutDnFormat;

        /// <summary>
        /// Completes when the first session is listening: the event subscription is active and every filter's
        /// worker is running, so any change made from now on is reported.
        /// </summary>
        public Task Ready => this._ready.Task;

        internal Func<ChannelWriter<EdirEvent>, CancellationToken, Task<IAsyncDisposable>> StartStream { get; init; }

        internal Func<CancellationToken, Task<LdapConnection?>> ConnectReader { get; init; }

        internal TimeSpan StopTimeout { get; init; } = WorkerStopTimeout;

        internal TimeSpan CancelTimeout { get; init; } = WorkerCancelTimeout;

        public EventMonitor(
            BerylliumOptions options,
            LdapConnectionFactory connectionFactory,
            IFilterHandlerFactory handlerFactory,
            ILogger<EventMonitor> logger,
            BerylliumMetrics? metrics = null,
            TimeProvider? time = null)
        {
            this._time = time ?? TimeProvider.System;
            this._options = options;
            this._connectionFactory = connectionFactory;
            this._handlerFactory = handlerFactory;
            this._logger = logger;
            this._metrics = metrics;
            this._ignored = new HashSet<string>(options.IgnoredAttributes, StringComparer.OrdinalIgnoreCase);
            this._passwordAttributes = new HashSet<string>(options.EffectivePasswordAttributes, StringComparer.OrdinalIgnoreCase);
            this._writer = options.WriterDn is { } writer ? DN.Normalize(writer) : null;
            this.StartStream = async (writer, ct) =>
            {
                EdirEventStream stream = new(this._options, this._connectionFactory, this._logger);
                try
                {
                    await stream.StartAsync(writer, ct);
                    return stream;
                }
                catch
                {
                    await stream.DisposeAsync();
                    throw;
                }
            };
            this.ConnectReader = async ct => await this._connectionFactory.CreateBoundConnectionAsync(ct);
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            this._logger.LogInformation("eDirectory monitor starting: {Host}:{Port}, {Count} filter(s)",
                this._options.Host, this._options.Port, this._options.Filters.Count);
            return this.RunAsync(stoppingToken);
        }

        public async Task RunAsync(CancellationToken stoppingToken)
        {
            TimeSpan initialDelay = TimeSpan.FromSeconds(this._options.ReconnectDelaySeconds);
            TimeSpan maxDelay = TimeSpan.FromSeconds(this._options.MaxReconnectDelaySeconds);
            TimeSpan delay = initialDelay;

            SpoolStore? store = null;
            Dictionary<string, EventSpool>? spools = null;
            List<(MonitoredSearch Filter, IFilterHandler Handler, EventSpool? Spool)> handlers = [];
            try
            {
                store = OpenStore();
                if (store is not null)
                {
                    string directory = store.Directory;
                    this._metrics?.TrackSpool(() => SpoolStore.CountsOf(directory, BerylliumMetrics.SpoolBusyTimeout), this._options.Filters.Select(f => f.Name));
                }

                spools = store is null ? null
                    : this._options.Filters.ToDictionary(f => f.Name, f => store.For(f.Name), StringComparer.Ordinal);

                // One handler per filter for the lifetime of the monitor (it survives reconnects). Added one by one, so the
                // finally below disposes those already made if a later one fails.
                foreach (MonitoredSearch filter in this._options.Filters)
                {
                    IFilterHandler handler = this._handlerFactory.Create(filter);
                    handlers.Add((filter, handler, spools?[filter.Name]));
                    this._logger.LogInformation("[{Filter}] Handled by {Handler}", filter.Name, handler.Name);
                }

                while (!stoppingToken.IsCancellationRequested)
                {
                    long started = this._time.GetTimestamp();
                    Exception? failure = null;
                    try
                    {
                        await RunSessionAsync(handlers, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }

                    // A session that ran for a while counts as healthy: reset the back-off.
                    if (this._time.GetElapsedTime(started) > TimeSpan.FromMinutes(5))
                    {
                        delay = initialDelay;
                    }

                    // Randomized, so services that lost the same server do not all reconnect at the same moment.
                    TimeSpan wait = Backoff.Jitter(delay, maxDelay, Random.Shared.NextDouble());
                    if (failure is not null)
                    {
                        this._metrics?.SessionFailed();
                        this._logger.LogError(failure, "eDirectory event monitoring failed; reconnecting in {DelaySeconds:0.#} s", wait.TotalSeconds);
                    }

                    await Task.Delay(wait, this._time, stoppingToken);
                    delay = Backoff.Double(delay, maxDelay);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            finally
            {
                this._ready.TrySetCanceled(CancellationToken.None);
                foreach ((MonitoredSearch filter, IFilterHandler handler, _) in handlers)
                {
                    if (this._stuck.Any(w => w.IsAlive && ReferenceEquals(w.Handler, handler)))
                    {
                        // Its worker is still inside the handler; disposing it now would pull resources from under it.
                        this._logger.LogWarning("[{Filter}] Handler still running at shutdown; not disposed", filter.Name);
                        continue;
                    }
                    if (handler is IAsyncDisposable asyncDisposable)
                    {
                        await asyncDisposable.DisposeAsync();
                    }
                    else
                    {
                        (handler as IDisposable)?.Dispose();
                    }
                }
                this._metrics?.UntrackSpool();
                store?.Dispose(); // commits what is queued and releases the folder lock; later removes by a stuck worker are lost (the event is handled again)
                this._logger.LogInformation("eDirectory event monitoring stopped");
            }
        }

        /// <summary>
        /// The pending-events database, or null when events are not persisted. Warns about events of filters no longer
        /// configured, which are not handled.
        /// </summary>
        private SpoolStore? OpenStore()
        {
            if (!this._options.PersistPendingEvents)
            {
                return null;
            }

            IGrouping<string, MonitoredSearch>? shared = this._options.Filters.GroupBy(f => f.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            if (shared is not null)
            {
                throw new InvalidOperationException($"More than one filter is named \"{shared.Key}\"; filter names must be unique.");
            }

            string root = this._options.EffectivePendingEventsDirectory;
            SpoolStore.CreateRoot(root);
            SpoolStore store = new(root, this._logger);
            this._logger.LogInformation("Events not handled yet are kept in {Path}", store.DatabasePath);

            HashSet<string> configured = this._options.Filters.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            foreach ((string filter, (int pending, int poison)) in store.Counts())
            {
                if (!configured.Contains(filter) && pending > 0)
                {
                    this._logger.LogWarning("{Count} events of filter \"{Filter}\", which is no longer configured, are kept in {Path} and not handled",
                        pending, filter, store.DatabasePath);
                }

                if (poison > 0)
                {
                    this._logger.LogWarning("[{Filter}] {Count} events are set aside in the poison_events table of {Path}", filter, poison, store.DatabasePath);
                }
            }
            return store;
        }

        private async Task RunSessionAsync(List<(MonitoredSearch Filter, IFilterHandler Handler, EventSpool? Spool)> handlers, CancellationToken ct)
        {
            await WaitForStuckWorkersAsync(ct);

            Channel<EdirEvent> channel = Channel.CreateUnbounded<EdirEvent>(new UnboundedChannelOptions { SingleReader = true });
            using CancellationTokenSource readerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using CancellationTokenSource workerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            List<FilterChecker> checkers = [];
            List<FilterWorker> workers = []; // every lane of every filter
            List<FilterGroup> groups = [];
            CheckStage? checks = null;
            IAsyncDisposable? stream = null;
            bool listening = false;
            try
            {
                stream = await this.StartStream(channel.Writer, ct);
                DateTimeOffset streamOpenedAt = DateTimeOffset.UtcNow;

                void endSession() { try { readerStop.Cancel(); } catch (ObjectDisposedException) { } }

                // Filter checks: shared by all filters, one LDAP connection each.
                int checkerCount = Math.Clamp(this._options.FilterCheckWorkers, 1, MonitoredSearch.MaxWorkers);
                TimeSpan checkTimeout = TimeSpan.FromSeconds(Math.Max(10, this._options.ConnectTimeoutSeconds));
                for (int lane = 0; lane < checkerCount; lane++)
                {
                    LdapConnection? reader = await this.ConnectReader(ct);
                    checkers.Add(new FilterChecker(reader, reader is null ? null : async token => (await this.ConnectReader(token))!,
                        this._logger, workerStop, checkTimeout, endSession, lane, checkerCount));
                }
                checks = new CheckStage(checkers);

                // Delivery: each filter's own workers, no LDAP connection.
                foreach ((MonitoredSearch filter, IFilterHandler handler, EventSpool? spool) in handlers)
                {
                    int laneCount = Math.Clamp(filter.Workers, 1, MonitoredSearch.MaxWorkers);
                    List<FilterWorker> lanes = new(laneCount);
                    for (int lane = 0; lane < laneCount; lane++)
                    {
                        FilterWorker worker = new(filter, handler, this._logger, workerStop, spool, endSession, lane, laneCount);
                        workers.Add(worker);
                        lanes.Add(worker);
                    }
                    FilterGroup group = new(filter, lanes, spool, this._logger);
                    groups.Add(group);
                    // Events left by the last session or run go first; the stream is not read until all workers exist.
                    int restored = group.RestorePending(checks);
                    if (restored > 0)
                    {
                        this._logger.LogInformation("[{Filter}] Replaying {Count} events not handled before", filter.Name, restored);
                    }
                }
                foreach (FilterWorker worker in workers)
                {
                    worker.Start();
                }

                foreach (FilterChecker checker in checkers)
                {
                    checker.Start();
                }

                listening = true;
                if (this._gapStart is { } gapStart)
                {
                    this._logger.LogWarning(
                        "Event stream re-established. Changes made between {From:u} and {To:u} were not seen and will not be reported.",
                        gapStart, streamOpenedAt);
                }

                this._gapStart = null;
                this._ready.TrySetResult();
                this._metrics?.SessionStarted(checkers, groups);

                try
                {
                    await foreach (EdirEvent e in channel.Reader.ReadAllAsync(readerStop.Token))
                    {
                        Dispatch(e, groups, checks);
                    }

                    this._logger.LogInformation("Event stream closed; re-establishing");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && Faults(checkers, workers).Any())
                {
                    // a worker failed and ended the session; its error is rethrown below
                }
            }
            finally
            {
                if (listening)
                {
                    this._gapStart = DateTimeOffset.UtcNow;
                }

                if (stream is not null)
                {
                    await stream.DisposeAsync();
                }

                this._metrics?.StreamClosed();
                if (listening && checks is not null)
                {
                    // Queue any events the stream had already read before closing (saved unchecked if not checked in time).
                    while (channel.Reader.TryRead(out EdirEvent? e))
                    {
                        Dispatch(e, groups, checks);
                    }
                }
                try
                {
                    await StopWorkersAsync(checkers, workers, workerStop);
                }
                finally
                {
                    this._metrics?.SessionEnded();
                }
            }

            if (Faults(checkers, workers).FirstOrDefault() is { } fault)
            {
                ExceptionDispatchInfo.Throw(fault);
            }
        }

        private static IEnumerable<Exception> Faults(List<FilterChecker> checkers, List<FilterWorker> workers) =>
            checkers.Select(c => c.Fault).Concat(workers.Select(w => w.Fault)).OfType<Exception>();

        /// <summary>
        /// Ends a session's two stages in order: the filter checks first (what passes still goes to the delivery workers),
        /// then the delivery workers. When a session ends on its own, both finish what is queued within one
        /// <see cref="StopTimeout"/>; when the service stops (also during that wait), they are cancelled at once. Events
        /// not checked by then are saved unchecked for the next session. A worker that still runs after cancellation (a
        /// handler ignoring its token) is kept, not disposed under it, and the next session waits for it, so a filter's
        /// handler is never called by two sessions at once.
        /// </summary>
        private async Task StopWorkersAsync(List<FilterChecker> checkers, List<FilterWorker> workers, CancellationTokenSource workerStop)
        {
            using CancellationTokenRegistration abortOnStop = workerStop.Token.Register(() =>
            {
                foreach (FilterChecker checker in checkers)
                {
                    checker.Abort(); // unblocks a filter check stuck on a dead connection
                }
            });

            // One deadline for both stages and all of their threads and loops, so slow filters do not add up their timeouts.
            DateTimeOffset deadline = DateTimeOffset.UtcNow + this.StopTimeout;

            foreach (FilterChecker checker in checkers)
            {
                checker.Complete();
            }

            await DrainAsync([.. checkers.Select(c => new Stage($"Filter check {c.Name}", () => c.Pending, c.Completion))],
                deadline, workerStop, "{Name} still running {TimeoutSeconds} s after cancellation; the events it had queued are lost");
            // Saved in the order the events arrived, whichever checker had them, so they are read back in that order.
            List<FilterChecker> stopped = [.. checkers.Where(c => c.Completion.IsCompleted)];
            KeepUnchecked(CheckStage.InOrder(stopped.Select(c => c.TakeLeftovers())));
            foreach (FilterChecker checker in stopped)
            {
                checker.Dispose();
            }

            // On a session end, workers finish what is queued; on service stop, workerStop is already cancelled.
            foreach (FilterWorker worker in workers)
            {
                worker.Complete();
            }

            if (workerStop.IsCancellationRequested && !this._options.PersistPendingEvents)
            {
                foreach (FilterWorker worker in workers.Where(w => w.Pending > 0))
                {
                    this._logger.LogWarning("[{Filter}] Service stopping: {Pending} queued events of {Worker} are dropped (PersistPendingEvents is off)",
                        worker.FilterName, worker.Pending, worker.Name);
                }
            }

            await DrainAsync([.. workers.Select(w => new Stage($"[{w.Name}] Worker", () => w.Pending, w.Completion))],
                deadline, workerStop, "{Name} still running {TimeoutSeconds} s after cancellation; its handler ignores the cancellation token. " +
                                      "Monitoring resumes when it returns.");
            foreach (FilterWorker worker in workers)
            {
                if (!worker.Completion.IsCompleted)
                {
                    this._stuck.Add(worker);
                }
                else
                {
                    worker.Dispose();
                }
            }
        }

        /// <summary>A checker or worker being stopped: its name for logs, its queue length, and a task that completes (never faults) when it has stopped.</summary>
        private sealed record Stage(string Name, Func<int> Pending, Task Completion);

        /// <summary>
        /// Waits for the stages until the deadline (not at all once <paramref name="stop"/> is cancelled; a stop during
        /// the wait ends it at once), then cancels the late ones and waits <see cref="CancelTimeout"/> more, logging those
        /// still running.
        /// </summary>
        private async Task DrainAsync(List<Stage> stages, DateTimeOffset deadline, CancellationTokenSource stop,
            string stillRunningMessage)
        {
            if (!stop.IsCancellationRequested)
            {
                await WaitAsync(stages, Remaining(deadline), stop.Token);
            }

            List<Stage> late = [.. stages.Where(s => !s.Completion.IsCompleted)];
            if (late.Count == 0)
            {
                return;
            }

            if (!stop.IsCancellationRequested)
            {
                foreach (Stage stage in late)
                {
                    this._logger.LogWarning("{Name} did not stop within {TimeoutSeconds} s ({Pending} events queued{Kept}); cancelling it",
                        stage.Name, this.StopTimeout.TotalSeconds, stage.Pending(), this._options.PersistPendingEvents ? ", kept for the next session" : "");
                }
            }

            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            await WaitAsync(late, this.CancelTimeout, CancellationToken.None);
            foreach (Stage stage in late.Where(s => !s.Completion.IsCompleted))
            {
                this._logger.LogError(stillRunningMessage, stage.Name, this.CancelTimeout.TotalSeconds);
            }
        }

        /// <summary>Waits until all stages have stopped, the timeout passes or <paramref name="ct"/> is cancelled, whichever is first.</summary>
        private static async Task WaitAsync(List<Stage> stages, TimeSpan timeout, CancellationToken ct)
        {
            try
            {
                await Task.WhenAll(stages.Select(s => s.Completion)).WaitAsync(timeout, ct);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// Events a filter check did not get to: saved unchecked, so the next session checks them (or dropped, with a
        /// warning, when events are not persisted).
        /// </summary>
        private void KeepUnchecked(List<CheckItem> left)
        {
            foreach (IGrouping<FilterGroup, CheckItem> group in left.GroupBy(i => i.Group))
            {
                if (!this._options.PersistPendingEvents)
                {
                    this._logger.LogWarning("[{Filter}] {Count} events not checked yet are dropped (PersistPendingEvents is off)",
                        group.Key.Name, group.Count());
                    continue;
                }
                int saved = group.Key.SaveUnchecked([.. group.Select(i => i.Event)]);
                this._logger.LogInformation("[{Filter}] {Count} events not checked yet are kept for the next session", group.Key.Name, saved);
            }
        }

        private static TimeSpan Remaining(DateTimeOffset deadline)
        {
            TimeSpan left = deadline - DateTimeOffset.UtcNow;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        /// <summary>Before a new session: wait for workers of the last one that had not stopped, so handlers are never shared.</summary>
        private async Task WaitForStuckWorkersAsync(CancellationToken ct)
        {
            Task all = Task.WhenAll(this._stuck.Select(w => w.Completion));
            while (!all.IsCompleted)
            {
                this._logger.LogWarning("Waiting for the handler of {Filters} to return before reconnecting",
                    string.Join(", ", this._stuck.Where(w => w.IsAlive).Select(w => w.Name)));
                try { await all.WaitAsync(TimeSpan.FromMinutes(1), ct); }
                catch (TimeoutException) { } // logged again
            }
            foreach (FilterWorker worker in this._stuck)
            {
                worker.Dispose();
            }

            this._stuck.Clear();
        }

        /// <summary>
        /// True when the change was made by the writer account (<paramref name="writer"/>, normalized), so it is reported to
        /// no filter: no handler reacts to a write-back, its own or another's (loopback prevention). DNs are compared
        /// case-insensitively, ignoring spaces around ',', '=' and '+'.
        /// </summary>
        internal static bool IsWriterChange(string? writer, string? perpetrator) =>
            writer is not null && !string.IsNullOrEmpty(perpetrator) && DN.Normalize(perpetrator) == writer;

        /// <summary>Runs on the event reader: map the event once, hand it to every filter it concerns.</summary>
        private void Dispatch(EdirEvent e, List<FilterGroup> groups, CheckStage checks)
        {
            this._metrics?.EventRead();
            this._logger.LogDebug("Event {Type} {Entry} attr={Attribute} newDn={NewDn} class={Class} by {Perpetrator}",
                e.TypeName, e.Entry, e.Attribute, e.NewDn, e.ClassId, e.Perpetrator);

            if (!this._warnedAboutDnFormat && !string.IsNullOrEmpty(e.Entry) && !DN.LooksLikeLdapDn(e.Entry))
            {
                this._warnedAboutDnFormat = true;
                this._logger.LogWarning("eDirectory reported a name that is not an LDAP DN ({Entry}); base DN matching will not work for such events", e.Entry);
            }

            ClassifiedEvent? change = EventClassifier.Classify(e, this._passwordAttributes);
            if (change is null || change.Attribute is not null && this._ignored.Contains(change.Attribute.Attribute))
            {
                return;
            }

            if (IsWriterChange(this._writer, e.Perpetrator))
            {
                this._logger.LogDebug("{Type} on {Dn} skipped: made by the writer account", e.TypeName, change.Dn);
                return;
            }

            foreach (FilterGroup group in groups)
            {
                if (!group.Accepts(change))
                {
                    continue;
                }

                checks.Post(group, PendingEvent.From(e, change, DateTimeOffset.UtcNow));
            }
        }
    }
}