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
    /// (<see cref="FilterPipeline"/>, one by default), which call its handler and hold no LDAP connection, so filters are
    /// delivered in parallel and a slow handler does not hold up the others or make the checks late. Within a filter,
    /// changes to one entry are handled one at a time in event order (with one worker, all changes are); across filters
    /// there is no ordering.
    ///
    /// With <see cref="BerylliumOptions.PersistPendingEvents"/>, every event that passes the check is saved to disk
    /// (<see cref="EventSpool"/>) until its handler has run, and events still waiting for the check when a session ends
    /// are saved unchecked, so events that were queued when the service stopped are handled after the next start, before
    /// new ones. A session is only the stream and the filter checks: the delivery workers and handlers run from startup
    /// to shutdown, so a reconnect neither interrupts a handler nor waits for one, and events left unchecked are checked
    /// first by the next session, from memory. eDirectory cannot replay events, though: changes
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
        private readonly string? _writerDn; // normalized WriterAccount DN, or null
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DateTimeOffset? _gapStart;
        private readonly List<(FilterPipeline Pipeline, PendingEvent Event)> _carried = []; // to check first in the next session
        private bool _warnedAboutDnFormat;

        /// <summary>
        /// Completes when the first session is listening: the event subscription is active and every filter's
        /// worker is running, so any change made from now on is reported.
        /// </summary>
        public Task Ready => this._ready.Task;

        internal Func<ChannelWriter<EdirEvent>, CancellationToken, Task<IAsyncDisposable>> StartStream { get; init; }

        internal Func<CancellationToken, Task<LdapConnection?>> ConnectReader { get; init; }

        /// <summary>Replaces the filter checks' search (tests).</summary>
        internal Func<FilterPipeline, ClassifiedEvent, CancellationToken, Task<FilterCheckResult>>? CheckOverride { get; init; }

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
            this._passwordAttributes = options.PasswordAttributeSet();
            this._writerDn = options.WriterDn is { } writerDn ? DN.Normalize(writerDn) : null;
            this.StartStream = async (writer, ct) =>
            {
                EdirEventStream stream = new(this._options, this._connectionFactory, this._logger, this._time);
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
            return RunAsync(stoppingToken);
        }

        public async Task RunAsync(CancellationToken stoppingToken)
        {
            SpoolStore? store = null;
            List<(FilterOptions Filter, IFilterHandler Handler, EventSpool? Spool)> handlers = [];
            using CancellationTokenSource workerStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            List<FilterWorker> workers = []; // every lane of every filter
            List<FilterPipeline> pipelines = [];
            try
            {
                store = OpenStore();
                if (store is not null)
                {
                    string directory = store.Directory;
                    this._metrics?.TrackSpool(() => SpoolStore.CountsOf(directory, BerylliumMetrics.SpoolBusyTimeout), this._options.Filters.Select(f => f.Name));
                }

                CreateHandlers(store, handlers);
                CreatePipelines(handlers, workers, pipelines, workerStop);
                this._metrics?.TrackFilters(pipelines);
                foreach (FilterWorker worker in workers)
                {
                    worker.Start();
                }

                await RunSessionsAsync(pipelines, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            finally
            {
                _ = this._ready.TrySetCanceled(CancellationToken.None);
                await StopWorkersAsync(workers, workerStop);
                await DisposeHandlersAsync(handlers, workers);
                this._metrics?.UntrackFilters();
                this._metrics?.UntrackSpool();
                store?.Dispose(); // commits what is queued and releases the folder lock; later removes by a stuck worker are lost (the event is handled again)
                this._logger.LogInformation("eDirectory event monitoring stopped");
            }
        }

        /// <summary>
        /// One handler per filter for the lifetime of the monitor (it survives reconnects). Added to
        /// <paramref name="handlers"/> one by one, so those already made are disposed if a later one fails.
        /// </summary>
        private void CreateHandlers(SpoolStore? store, List<(FilterOptions Filter, IFilterHandler Handler, EventSpool? Spool)> handlers)
        {
            Dictionary<string, EventSpool>? spools = store is null ? null
                : this._options.Filters.ToDictionary(f => f.Name, f => store.For(f.Name), StringComparer.Ordinal);

            foreach (FilterOptions filter in this._options.Filters)
            {
                IFilterHandler handler = this._handlerFactory.Create(filter);
                handlers.Add((filter, handler, spools?[filter.Name]));
                this._logger.LogInformation("[{Filter}] Handled by {Handler}", filter.Name, handler.Name);
            }
        }

        /// <summary>
        /// The delivery workers: each filter's own, no LDAP connection. Like the handlers, they run for as long as the
        /// service, across reconnects: a reconnect neither interrupts a handler nor waits for one. Events left by the last
        /// run are read back here, for the first session to check.
        /// </summary>
        private void CreatePipelines(List<(FilterOptions Filter, IFilterHandler Handler, EventSpool? Spool)> handlers,
            List<FilterWorker> workers, List<FilterPipeline> pipelines, CancellationTokenSource workerStop)
        {
            foreach ((FilterOptions filter, IFilterHandler handler, EventSpool? spool) in handlers)
            {
                int laneCount = Math.Clamp(filter.Workers, 1, FilterOptions.MaxWorkers);
                List<FilterWorker> lanes = new(laneCount);
                for (int lane = 0; lane < laneCount; lane++)
                {
                    FilterWorker worker = new(filter, handler, this._logger, workerStop, spool, lane, laneCount, this._time);
                    workers.Add(worker);
                    lanes.Add(worker);
                }
                FilterPipeline pipeline = new(filter, lanes, spool, this._logger);
                pipelines.Add(pipeline);
                List<PendingEvent> pending = spool?.Load() ?? [];
                this._carried.AddRange(pending.Select(carriedEvent => (pipeline, carriedEvent)));
                if (pending.Count > 0)
                {
                    this._logger.LogInformation("[{Filter}] Replaying {Count} events not handled before", filter.Name, pending.Count);
                }
            }
        }

        /// <summary>
        /// Runs one session after another until the service stops, waiting longer between them while they keep failing.
        /// </summary>
        private async Task RunSessionsAsync(List<FilterPipeline> pipelines, CancellationToken stoppingToken)
        {
            TimeSpan initialDelay = TimeSpan.FromSeconds(this._options.ReconnectDelaySeconds);
            TimeSpan maxDelay = TimeSpan.FromSeconds(this._options.MaxReconnectDelaySeconds);
            TimeSpan delay = initialDelay;
            while (!stoppingToken.IsCancellationRequested)
            {
                long startedAt = this._time.GetTimestamp();
                Exception? failure = null;
                try
                {
                    await RunSessionAsync(pipelines, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                // A session that ran for a while counts as healthy: reset the back-off.
                if (this._time.GetElapsedTime(startedAt) > TimeSpan.FromMinutes(5))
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

        /// <summary>Disposes the handlers, except one whose worker is still inside it.</summary>
        private async Task DisposeHandlersAsync(List<(FilterOptions Filter, IFilterHandler Handler, EventSpool? Spool)> handlers,
            List<FilterWorker> workers)
        {
            foreach ((FilterOptions filter, IFilterHandler handler, _) in handlers)
            {
                if (workers.Any(w => w.IsAlive && ReferenceEquals(w.Handler, handler)))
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

            IGrouping<string, FilterOptions>? shared = this._options.Filters.GroupBy(f => f.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            if (shared is not null)
            {
                throw new InvalidOperationException($"More than one filter is named \"{shared.Key}\"; filter names must be unique.");
            }

            string root = this._options.EffectivePendingEventsDirectory;
            SpoolStore.CreateRoot(root);
            SpoolStore store = new(root, this._logger);
            this._logger.LogInformation("Events not handled yet are kept in {Path}", store.DatabasePath);

            HashSet<string> configured = this._options.Filters.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            foreach ((string filterName, (int pending, int poison)) in store.Counts())
            {
                if (!configured.Contains(filterName) && pending > 0)
                {
                    this._logger.LogWarning("{Count} events of filter \"{Filter}\", which is no longer configured, are kept in {Path} and not handled",
                        pending, filterName, store.DatabasePath);
                }

                if (poison > 0)
                {
                    this._logger.LogWarning("[{Filter}] {Count} events are set aside in the poison_events table of {Path}", filterName, poison, store.DatabasePath);
                }
            }
            return store;
        }

        /// <summary>
        /// One session: opens the event stream and the filter checks, hands events on until the stream closes, a check
        /// fails or the service stops, then ends the checks. Throws the error of a failed check.
        /// </summary>
        private async Task RunSessionAsync(List<FilterPipeline> pipelines, CancellationToken ct)
        {
            Channel<EdirEvent> channel = Channel.CreateUnbounded<EdirEvent>(new UnboundedChannelOptions { SingleReader = true });
            using CancellationTokenSource readerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using CancellationTokenSource checkStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            List<FilterChecker> checkers = [];
            CheckStage? checks = null;
            IAsyncDisposable? stream = null;
            DeleteTracker deletes = new(); // this session's stream only: the entry may be created again during a gap
            bool listening = false;
            try
            {
                stream = await this.StartStream(channel.Writer, ct);
                DateTimeOffset streamOpenedAt = this._time.GetUtcNow();

                void EndSession() { try { readerStop.Cancel(); } catch (ObjectDisposedException) { } }

                await ConnectCheckersAsync(checkers, checkStop, EndSession, ct);
                checks = new CheckStage(checkers);

                RestoreCarried(checks);
                foreach (FilterChecker checker in checkers)
                {
                    checker.Start();
                }

                listening = true;
                ReportGap(streamOpenedAt);
                _ = this._ready.TrySetResult();
                this._metrics?.SessionStarted(checkers);

                try
                {
                    await foreach (EdirEvent rawEvent in channel.Reader.ReadAllAsync(readerStop.Token))
                    {
                        Dispatch(rawEvent, pipelines, checks, deletes);
                    }

                    this._logger.LogInformation("Event stream closed; re-establishing");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && Faults(checkers).Any())
                {
                    // a filter check failed and ended the session; its error is rethrown below
                }
            }
            finally
            {
                if (listening)
                {
                    this._gapStart = this._time.GetUtcNow();
                }

                if (stream is not null)
                {
                    await stream.DisposeAsync();
                }

                this._metrics?.StreamClosed();
                if (listening && checks is not null)
                {
                    // Queue any events the stream had already read before closing (kept for the next session if not checked in time).
                    while (channel.Reader.TryRead(out EdirEvent? rawEvent))
                    {
                        Dispatch(rawEvent, pipelines, checks, deletes);
                    }
                }
                try
                {
                    await StopChecksAsync(checkers, checkStop, ct);
                }
                finally
                {
                    this._metrics?.SessionEnded();
                }
            }

            if (Faults(checkers).FirstOrDefault() is { } fault)
            {
                ExceptionDispatchInfo.Throw(fault);
            }
        }

        /// <summary>
        /// The session's filter checks, shared by all filters, one LDAP connection each. Added to
        /// <paramref name="checkers"/> one by one, so those already made are stopped if a later one cannot connect.
        /// </summary>
        private async Task ConnectCheckersAsync(List<FilterChecker> checkers, CancellationTokenSource checkStop, Action endSession, CancellationToken ct)
        {
            int checkerCount = Math.Clamp(this._options.FilterCheckWorkers, 1, FilterOptions.MaxWorkers);
            TimeSpan checkTimeout = TimeSpan.FromSeconds(Math.Max(10, this._options.ConnectTimeoutSeconds));
            for (int lane = 0; lane < checkerCount; lane++)
            {
                LdapConnection? searchConnection = await this.ConnectReader(ct);
                checkers.Add(new FilterChecker(searchConnection, searchConnection is null ? null : async token => (await this.ConnectReader(token))!,
                    this._logger, checkStop, checkTimeout, endSession, lane, checkerCount)
                { CheckOverride = this.CheckOverride });
            }
        }

        /// <summary>
        /// Events the last session did not check (or the last run left on disk) go first, in the order they arrived, behind
        /// what the workers already have and ahead of the new ones. Call before the checkers start and the stream is read.
        /// </summary>
        private void RestoreCarried(CheckStage checks)
        {
            foreach ((FilterPipeline pipeline, PendingEvent carriedEvent) in this._carried)
            {
                checks.Restore(pipeline, carriedEvent);
            }
            this._carried.Clear();
        }

        /// <summary>Warns about the changes missed between the last session and <paramref name="streamOpenedAt"/>, if there was one.</summary>
        private void ReportGap(DateTimeOffset streamOpenedAt)
        {
            if (this._gapStart is { } gapStart)
            {
                this._logger.LogWarning(
                    "Event stream re-established. Changes made between {From:u} and {To:u} were not seen and will not be reported.",
                    gapStart, streamOpenedAt);
            }

            this._gapStart = null;
        }

        private static IEnumerable<Exception> Faults(List<FilterChecker> checkers) => checkers.Select(c => c.Fault).OfType<Exception>();

        /// <summary>
        /// Ends a session's filter checks. When the session ends on its own, they finish what is queued within
        /// <see cref="StopTimeout"/> (what passes goes to the delivery workers, which keep running); when the service stops
        /// (also during that wait), they are cancelled at once. Events not checked by then are kept for the next session.
        /// </summary>
        private async Task StopChecksAsync(List<FilterChecker> checkers, CancellationTokenSource checkStop, CancellationToken stopping)
        {
            using CancellationTokenRegistration abortOnStop = checkStop.Token.Register(() =>
            {
                foreach (FilterChecker checker in checkers)
                {
                    checker.Abort(); // unblocks a filter check stuck on a dead connection
                }
            });

            foreach (FilterChecker checker in checkers)
            {
                checker.Complete();
            }

            await DrainAsync([.. checkers.Select(c => new DrainTarget($"Filter check {c.Name}", null, () => c.Pending, c.Completion))],
                this._time.GetUtcNow() + this.StopTimeout, checkStop,
                "{Name} still running {TimeoutSeconds} s after cancellation; the events it had queued are lost");
            // Kept in the order the events arrived, whichever checker had them, so they are checked again in that order.
            List<FilterChecker> stopped = [.. checkers.Where(c => c.Completion.IsCompleted)];
            KeepUnchecked(CheckStage.InOrder(stopped.Select(c => c.TakeLeftovers())), stopping.IsCancellationRequested);
            foreach (FilterChecker checker in stopped)
            {
                checker.Dispose();
            }
        }

        /// <summary>
        /// Stops the delivery workers when the service stops: cancelled at once (the events they had stay on disk for the
        /// next run), then waited for up to <see cref="CancelTimeout"/>. A worker still inside a handler that ignores its
        /// token is not disposed, nor is its handler.
        /// </summary>
        private async Task StopWorkersAsync(List<FilterWorker> workers, CancellationTokenSource workerStop)
        {
            foreach (FilterWorker worker in workers)
            {
                worker.Complete();
            }

            if (!this._options.PersistPendingEvents)
            {
                foreach (FilterWorker worker in workers.Where(w => w.Pending > 0))
                {
                    this._logger.LogWarning("[{Filter}] Service stopping: {Pending} queued events of {Worker} are dropped (PersistPendingEvents is off)",
                        worker.FilterName, worker.Pending, worker.Name);
                }

                foreach (IGrouping<FilterPipeline, (FilterPipeline Pipeline, PendingEvent Event)> byPipeline in this._carried.GroupBy(c => c.Pipeline))
                {
                    this._logger.LogWarning("[{Filter}] Service stopping: {Count} events not checked yet are dropped (PersistPendingEvents is off)",
                        byPipeline.Key.Name, byPipeline.Count());
                }
            }
            this._carried.Clear();

            await workerStop.CancelAsync(); // already cancelled when the service stops; not when the monitor failed
            await DrainAsync([.. workers.Select(w => new DrainTarget($"Worker {w.Name}", w.FilterName, () => w.Pending, w.Completion))],
                this._time.GetUtcNow(), workerStop, "{Name} still running {TimeoutSeconds} s after cancellation; its handler ignores the cancellation token");
            foreach (FilterWorker worker in workers.Where(w => w.Completion.IsCompleted))
            {
                worker.Dispose();
            }
        }

        /// <summary>
        /// A checker or worker being stopped: its name for logs, the filter it belongs to (a worker; its lines then also go
        /// to the filter's trace file), its queue length, and a task that completes (never faults) when it has stopped.
        /// </summary>
        private sealed record DrainTarget(string Name, string? FilterName, Func<int> Pending, Task Completion);

        /// <summary>
        /// Waits for the targets until the deadline (not at all once <paramref name="stop"/> is cancelled; a stop during
        /// the wait ends it at once), then cancels the late ones and waits <see cref="CancelTimeout"/> more, logging those
        /// still running.
        /// </summary>
        private async Task DrainAsync(List<DrainTarget> targets, DateTimeOffset deadline, CancellationTokenSource stop,
            string stillRunningMessage)
        {
            if (!stop.IsCancellationRequested)
            {
                await WaitAsync(targets, Remaining(deadline), stop.Token);
            }

            List<DrainTarget> late = [.. targets.Where(t => !t.Completion.IsCompleted)];
            if (late.Count == 0)
            {
                return;
            }

            if (!stop.IsCancellationRequested)
            {
                foreach (DrainTarget target in late)
                {
                    LogTarget(LogLevel.Warning, target, "{Name} did not stop within {TimeoutSeconds} s ({Pending} events queued{Kept}); cancelling it",
                        this.StopTimeout.TotalSeconds, target.Pending(), this._options.PersistPendingEvents ? ", kept for the next session" : "");
                }
            }

            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            await WaitAsync(late, this.CancelTimeout, CancellationToken.None);
            foreach (DrainTarget target in late.Where(t => !t.Completion.IsCompleted))
            {
                LogTarget(LogLevel.Error, target, stillRunningMessage, this.CancelTimeout.TotalSeconds);
            }
        }

        /// <summary>Logs <paramref name="message"/>, which starts with <c>{Name}</c>, about a target; a worker's line is tagged with its filter.</summary>
        private void LogTarget(LogLevel level, DrainTarget target, string message, params object?[] args)
        {
            if (target.FilterName is null)
            {
                this._logger.Log(level, message, [target.Name, .. args]);
            }
            else
            {
                this._logger.Log(level, "[{Filter}] " + message, [target.FilterName, target.Name, .. args]);
            }
        }

        /// <summary>Waits until all targets have stopped, the timeout passes or <paramref name="ct"/> is cancelled, whichever is first.</summary>
        private async Task WaitAsync(List<DrainTarget> targets, TimeSpan timeout, CancellationToken ct)
        {
            try
            {
                await Task.WhenAll(targets.Select(static t => t.Completion)).WaitAsync(timeout, this._time, ct);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// Events a filter check did not get to (in the order they arrived): kept in memory for the next session, which
        /// checks them before any new event, so pending.db is not read again. They are also saved unchecked, so a stop or
        /// crash before the next session does not lose them; without <see cref="BerylliumOptions.PersistPendingEvents"/>
        /// they are kept in memory only, so when the service is stopping they are lost: StopWorkersAsync says so, and this
        /// does not say they are kept.
        /// </summary>
        private void KeepUnchecked(List<CheckItem> leftovers, bool stopping)
        {
            // AfterDelete applied only while the previous session's stream was open; the entry may exist again after the gap.
            PendingEvent[] kept = [.. leftovers.Select(static i => i.Event with { AfterDelete = false })];
            foreach (IGrouping<FilterPipeline, int> indicesByPipeline in Enumerable.Range(0, leftovers.Count).GroupBy(i => leftovers[i].Pipeline))
            {
                int[] itemIndices = [.. indicesByPipeline];
                IReadOnlyList<PendingEvent> saved = indicesByPipeline.Key.SaveUnchecked([.. itemIndices.Select(i => kept[i])]);
                for (int batchIndex = 0; batchIndex < itemIndices.Length; batchIndex++)
                {
                    kept[itemIndices[batchIndex]] = saved[batchIndex];
                }

                if (this._options.PersistPendingEvents || !stopping)
                {
                    this._logger.LogInformation("[{Filter}] {Count} events not checked yet are kept for the next session ({Saved} on disk)",
                        indicesByPipeline.Key.Name, itemIndices.Length, saved.Count(static e => e.Sequence > 0));
                }
            }

            this._carried.AddRange(leftovers.Select((item, i) => (item.Pipeline, kept[i])));
        }

        private TimeSpan Remaining(DateTimeOffset deadline)
        {
            TimeSpan left = deadline - this._time.GetUtcNow();
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        /// <summary>
        /// True when the change was made by the writer account (<paramref name="writerDn"/>, normalized), so it is reported to
        /// no filter: no handler reacts to a write-back, its own or another's (loopback prevention). DNs are compared
        /// case-insensitively, ignoring spaces around ',', '=' and '+'.
        /// </summary>
        internal static bool IsWriterChange(string? writerDn, string? perpetrator) =>
            writerDn is not null && !string.IsNullOrEmpty(perpetrator) && DN.Normalize(perpetrator) == writerDn;

        /// <summary>Runs on the event reader: map the event once, hand it to every filter it concerns.</summary>
        private void Dispatch(EdirEvent e, List<FilterPipeline> pipelines, CheckStage checks, DeleteTracker deletes)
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
            if (change is null)
            {
                return;
            }

            // Every event counts here, also those no filter takes (or made by the writer): any of them may show that a
            // deleted entry exists again.
            DateTimeOffset receivedAt = this._time.GetUtcNow();
            bool afterDelete = deletes.IsRemovalAfterDelete(e.EventType, change, receivedAt);
            if (change.Attribute is not null && this._ignored.Contains(change.Attribute.Attribute))
            {
                return;
            }

            if (IsWriterChange(this._writerDn, e.Perpetrator))
            {
                this._logger.LogDebug("{Type} on {Dn} skipped: made by the writer account", e.TypeName, change.Dn);
                return;
            }

            foreach (FilterPipeline pipeline in pipelines)
            {
                if (!pipeline.Accepts(change))
                {
                    continue;
                }

                checks.Post(pipeline, PendingEvent.From(e, change, receivedAt) with { AfterDelete = afterDelete });
            }
        }
    }
}