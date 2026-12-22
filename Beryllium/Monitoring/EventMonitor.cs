using System.Threading.Channels;

using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// Reports eDirectory events as they arrive, one change per event. The only state is the queue of events not
    /// handled yet, kept on disk (see below).
    ///
    /// One event stream serves all filters. The reader maps each event to a change once (<see cref="EventClassifier"/>) and
    /// hands it to every filter whose base DN, scope, object classes, attributes and change types match. All of these are
    /// matched on what the events themselves carry; the directory is not searched. The first events of a new entry do not
    /// name its class, so for a filter with object classes they wait for one that does (<see cref="UnnamedClassHold"/>). A filter's delivery workers
    /// (<see cref="FilterPipeline"/>, one by default) call its handler, so filters are delivered in parallel and a slow
    /// handler does not hold up the others. Within a filter, changes to one entry are handled one at a time in event order
    /// (with one worker, all changes are); across filters there is no ordering.
    ///
    /// With <see cref="BerylliumOptions.PersistPendingEvents"/>, every event a filter takes is saved to disk
    /// (<see cref="EventSpool"/>) until its handler has run, so events that were queued when the service stopped are
    /// handled after the next start, before new ones. A session is only the stream: the delivery workers and handlers run
    /// from startup to shutdown, so a reconnect neither interrupts a handler nor waits for one. eDirectory cannot replay
    /// events, though: changes made while no stream is open (service stopped, connection lost) are not reported. Each
    /// reconnect logs the gap.
    /// The host runs it as a hosted service for as long as the service runs.
    /// </summary>
    public sealed class EventMonitor : BackgroundService
    {
        private static readonly TimeSpan WorkerCancelTimeout = TimeSpan.FromSeconds(10);

        private readonly BerylliumOptions _options;
        private readonly LdapConnectionFactory _connectionFactory;
        private readonly IFilterHandlerFactory _handlerFactory;
        private readonly ILogger _logger;
        private readonly TimeProvider _time;
        private readonly BerylliumMetrics? _metrics;
        private readonly HashSet<string> _ignored;
        private readonly HashSet<string> _passwordAttributes;
        private readonly HashSet<string>? _classes; // the classes the filters list; null: a filter takes every class
        private readonly string? _writerDn; // normalized WriterAccount DN, or null
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DateTimeOffset? _gapStart;
        private bool _warnedAboutDnFormat;

        /// <summary>
        /// Completes when the first session is listening: the event subscription is active and every filter's
        /// worker is running, so any change made from now on is reported.
        /// </summary>
        public Task Ready => this._ready.Task;

        internal Func<ChannelWriter<EdirEvent>, CancellationToken, Task<IAsyncDisposable>> StartStream { get; init; }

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
            this._ignored = new HashSet<string>(options.EffectiveIgnoredAttributes, StringComparer.OrdinalIgnoreCase);
            this._passwordAttributes = options.PasswordAttributeSet();
            this._classes = options.Filters.Any(static f => f.ObjectClass.Count == 0)
                ? null
                : new HashSet<string>(options.Filters.SelectMany(static f => f.ObjectClass), StringComparer.OrdinalIgnoreCase);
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
                try
                {
                    await StopWorkersAsync(workers, workerStop);
                    await DisposeHandlersAsync(handlers, workers);
                    this._metrics?.UntrackFilters();
                    this._metrics?.UntrackSpool();
                }
                finally
                {
                    store?.Dispose(); // commits what is queued and releases the folder lock; later removes by a stuck worker are lost (the event is handled again)
                }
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
        /// run are queued here, ahead of any new one; they are handled even while eDirectory cannot be reached.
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
                FilterPipeline pipeline = new(filter, lanes, spool);
                pipelines.Add(pipeline);
                int restored = pipeline.RestorePending();
                if (restored > 0)
                {
                    this._logger.LogInformation("[{Filter}] Replaying {Count} events not handled before", filter.Name, restored);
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

        /// <summary>
        /// Disposes the handlers, except one whose worker is still inside it. An error in one is logged: it must not keep
        /// the others, or pending.db, from closing.
        /// </summary>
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
                try
                {
                    if (handler is IAsyncDisposable asyncDisposable)
                    {
                        await asyncDisposable.DisposeAsync();
                    }
                    else
                    {
                        (handler as IDisposable)?.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    this._logger.LogError(ex, "[{Filter}] {Handler} failed while it was disposed", filter.Name, handler.Name);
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

        /// <summary>One session: opens the event stream and hands its events on until it closes or the service stops.</summary>
        private async Task RunSessionAsync(List<FilterPipeline> pipelines, CancellationToken ct)
        {
            Channel<EdirEvent> channel = Channel.CreateUnbounded<EdirEvent>(new UnboundedChannelOptions { SingleReader = true });
            DeleteTracker deletes = new(this._time); // this session's stream only: the entry may be created again during a gap
            UnnamedClassHold hold = new(this._logger, this._time);
            IAsyncDisposable stream = await this.StartStream(channel.Writer, ct);
            try
            {
                ReportGap(this._time.GetUtcNow());
                this._metrics?.SessionStarted();
                _ = this._ready.TrySetResult();

                while (await WaitForEventsAsync(channel.Reader, hold, ct))
                {
                    while (!ct.IsCancellationRequested && channel.Reader.TryRead(out EdirEvent? rawEvent))
                    {
                        Dispatch(rawEvent, pipelines, deletes, hold);
                        hold.ReleaseExpired();
                    }
                }

                this._logger.LogInformation("Event stream closed; re-establishing");
            }
            finally
            {
                this._gapStart = this._time.GetUtcNow();
                await stream.DisposeAsync();
                this._metrics?.StreamClosed();

                // Events the stream had already read before closing.
                while (channel.Reader.TryRead(out EdirEvent? rawEvent))
                {
                    Dispatch(rawEvent, pipelines, deletes, hold);
                }
                hold.ReleaseAll();
            }
        }

        /// <summary>
        /// Waits for the stream's next events, delivering what <paramref name="hold"/> has waited long enough for meanwhile.
        /// False when the stream has closed. One wait on the channel at a time: a second one would cancel the first.
        /// </summary>
        private async Task<bool> WaitForEventsAsync(ChannelReader<EdirEvent> events, UnnamedClassHold hold, CancellationToken ct)
        {
            Task<bool> ready = events.WaitToReadAsync(ct).AsTask();
            // Not when cancelled: the delay then ends at once, and the loop would run idle until the channel's wait ends too.
            while (!ready.IsCompleted && !ct.IsCancellationRequested && hold.Wait is { } wait)
            {
                if (wait > TimeSpan.Zero)
                {
                    using CancellationTokenSource stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    _ = await Task.WhenAny(ready, Task.Delay(wait, this._time, stopWaiting.Token));
                    await stopWaiting.CancelAsync(); // events that keep coming would otherwise leave a timer each
                }
                hold.ReleaseExpired();
            }
            return await ready;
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
                foreach (FilterWorker worker in workers)
                {
                    int dropped = worker.Pending + worker.InFlight;
                    if (dropped > 0)
                    {
                        this._logger.LogWarning("[{Filter}] Service stopping: {Count} queued or unfinished events of {Worker} are dropped (PersistPendingEvents is off)",
                            worker.FilterName, dropped, worker.Name);
                    }
                }
            }

            await workerStop.CancelAsync(); // already cancelled when the service stops; not when the monitor failed
            try
            {
                await Task.WhenAll(workers.Select(static w => w.Completion)).WaitAsync(this.CancelTimeout, this._time);
            }
            catch (TimeoutException)
            {
                foreach (FilterWorker worker in workers.Where(static w => !w.Completion.IsCompleted))
                {
                    this._logger.LogError("[{Filter}] Worker {Name} still running {TimeoutSeconds} s after cancellation; its handler ignores the cancellation token",
                        worker.FilterName, worker.Name, this.CancelTimeout.TotalSeconds);
                }
            }

            foreach (FilterWorker worker in workers.Where(w => w.Completion.IsCompleted))
            {
                worker.Dispose();
            }
        }

        /// <summary>
        /// True when the change was made by the writer account (<paramref name="writerDn"/>, normalized), so it is reported to
        /// no filter: no handler reacts to a write-back, its own or another's (loopback prevention). DNs are compared
        /// case-insensitively, ignoring spaces around ',', '=' and '+'.
        /// </summary>
        internal static bool IsWriterChange(string? writerDn, string? perpetrator) =>
            writerDn is not null && !string.IsNullOrEmpty(perpetrator) && DN.Normalize(perpetrator) == writerDn;

        /// <summary>Runs on the event reader: map the event once, hand it to every filter it concerns.</summary>
        private void Dispatch(EdirEvent e, List<FilterPipeline> pipelines, DeleteTracker deletes, UnnamedClassHold hold)
        {
            this._metrics?.EventRead();
            this._logger.LogDebug("Event {Type} {Entry} attr={Attribute} newDn={NewDn} class={Class} by {Perpetrator}",
                e.TypeName, e.Entry, e.Attribute, e.NewDn, e.ClassId, e.Perpetrator);

            hold.Observe(e); // before any check: an event that is not reported may still name the entry's class

            // Most events of a busy server are about entries no filter wants. One that names no class goes on: a new entry's
            // first events, or a password change.
            if (!string.IsNullOrEmpty(e.ClassId) && this._classes?.Contains(e.ClassId) == false)
            {
                return;
            }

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
            // deleted entry exists again. Those skipped above for their class do not matter: a CreateEntry names none, and
            // the later value removals of an entry of such a class are skipped too.
            DateTimeOffset receivedAt = this._time.GetUtcNow();
            if (deletes.IsRemovalAfterDelete(e.EventType, change))
            {
                return; // the delete or move itself is reported
            }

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
                if (pipeline.MatchesOnClass && UnnamedClassHold.IsUnnamed(e))
                {
                    if (pipeline.AcceptsAnyClass(change))
                    {
                        hold.Add(pipeline, PendingEvent.From(e, change, receivedAt));
                    }
                }
                else if (pipeline.Accepts(change, e.ClassId))
                {
                    pipeline.Deliver(PendingEvent.From(e, change, receivedAt));
                }
            }
        }
    }
}