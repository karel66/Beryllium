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
    /// One event stream serves all drivers: <see cref="EventDispatcher"/> hands each event to those that take it. A driver's
    /// delivery workers (<see cref="DriverPipeline"/>, one by default) call its handler, so drivers are delivered in
    /// parallel and a slow handler does not hold up the others. Within a driver, changes to one entry are handled one at a
    /// time in event order (with one worker, all changes are); across drivers there is no ordering.
    ///
    /// With <see cref="BerylliumOptions.PersistPendingEvents"/>, every event a driver takes is saved to disk
    /// (<see cref="EventSpool"/>) until its handler has run, so events that were queued when the service stopped are
    /// handled after the next start, before new ones. A session is only the stream: the delivery workers and handlers run
    /// from startup to shutdown, so a reconnect neither interrupts a handler nor waits for one. A pause of the handlers
    /// (<see cref="HandlerControl"/>) does not concern the monitor: the workers wait in the handler they were given. eDirectory cannot replay
    /// events, though: changes made while no stream is open (service stopped, connection lost) are not reported. Each
    /// reconnect logs the gap.
    /// The host runs it as a hosted service for as long as the service runs.
    /// </summary>
    public sealed class EventMonitor : BackgroundService
    {
        private static readonly TimeSpan WorkerCancelTimeout = TimeSpan.FromSeconds(10);

        private readonly BerylliumOptions _options;
        private readonly LdapConnectionFactory _connectionFactory;
        private readonly IDriverHandlerFactory _handlerFactory;
        private readonly ILogger _logger;
        private readonly TimeProvider _time;
        private readonly BerylliumMetrics? _metrics;
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DateTimeOffset? _gapStart;

        /// <summary>
        /// Completes when the first session is listening: the event subscription is active and every driver's
        /// worker is running, so any change made from now on is reported.
        /// </summary>
        public Task Ready => this._ready.Task;

        internal Func<ChannelWriter<EdirEvent>, CancellationToken, Task<IAsyncDisposable>> StartStream { get; init; }

        internal TimeSpan CancelTimeout { get; init; } = WorkerCancelTimeout;

        public EventMonitor(
            BerylliumOptions options,
            LdapConnectionFactory connectionFactory,
            IDriverHandlerFactory handlerFactory,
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
            this._logger.LogInformation("eDirectory monitor starting: {Host}:{Port}, {Count} driver(s)",
                this._options.Host, this._options.Port, this._options.Drivers.Count);
            return RunAsync(stoppingToken);
        }

        public async Task RunAsync(CancellationToken stoppingToken)
        {
            SpoolStore? store = null;
            using CancellationTokenSource workerStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            List<DriverPipeline> pipelines = [];
            try
            {
                store = OpenStore();
                if (store is not null)
                {
                    string directory = store.Directory;
                    this._metrics?.TrackSpool(() => SpoolStore.CountsOf(directory, BerylliumMetrics.SpoolBusyTimeout), this._options.Drivers.Select(f => f.Name));
                }

                CreatePipelines(store, pipelines, workerStop);
                RestorePending(pipelines);
                this._metrics?.TrackDrivers(pipelines);
                foreach (DriverPipeline pipeline in pipelines)
                {
                    pipeline.Start();
                }

                await RunSessionsAsync(new EventDispatcher(this._options, pipelines, this._logger, this._time, this._metrics), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            finally
            {
                _ = this._ready.TrySetCanceled(CancellationToken.None);
                try
                {
                    await StopPipelinesAsync(pipelines, workerStop);
                    this._metrics?.UntrackDrivers();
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
        /// One pipeline per driver, with its handler and workers, for the lifetime of the monitor: a reconnect neither
        /// interrupts a handler nor waits for one. Added to <paramref name="pipelines"/> one by one, so those already made
        /// are disposed if a later handler cannot be created.
        /// </summary>
        private void CreatePipelines(SpoolStore? store, List<DriverPipeline> pipelines, CancellationTokenSource workerStop)
        {
            foreach (DriverOptions driver in this._options.Drivers)
            {
                PausableHandler handler = this._handlerFactory.Create(driver);
                pipelines.Add(new DriverPipeline(driver, handler, this._logger, workerStop, store?.For(driver.Name), this._time));
                this._logger.LogInformation("[{Filter}] Handled by {Handler}", driver.Name, handler.Name);
            }
        }

        /// <summary>
        /// Queues the events left by the last run, ahead of any new one, once every handler is created. They are handled
        /// even while eDirectory cannot be reached.
        /// </summary>
        private void RestorePending(List<DriverPipeline> pipelines)
        {
            foreach (DriverPipeline pipeline in pipelines)
            {
                int restored = pipeline.RestorePending();
                if (restored > 0)
                {
                    this._logger.LogInformation("[{Filter}] Replaying {Count} events not handled before", pipeline.Name, restored);
                }
            }
        }

        /// <summary>
        /// Runs one session after another until the service stops, waiting longer between them while they keep failing.
        /// </summary>
        private async Task RunSessionsAsync(EventDispatcher dispatcher, CancellationToken stoppingToken)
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
                    await RunSessionAsync(dispatcher, stoppingToken);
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
        /// The pending-events database, or null when events are not persisted. Warns about events of drivers no longer
        /// configured, which are not handled.
        /// </summary>
        private SpoolStore? OpenStore()
        {
            if (!this._options.PersistPendingEvents)
            {
                return null;
            }

            string root = this._options.EffectivePendingEventsDirectory;
            SpoolStore.CreateRoot(root);
            SpoolStore store = new(root, this._logger);
            this._logger.LogInformation("Events not handled yet are kept in {Path}", store.DatabasePath);

            HashSet<string> configured = this._options.Drivers.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            foreach ((string driverName, (int pending, int poison)) in store.Counts())
            {
                if (!configured.Contains(driverName) && pending > 0)
                {
                    this._logger.LogWarning("{Count} events of driver \"{Filter}\", which is no longer configured, are kept in {Path} and not handled",
                        pending, driverName, store.DatabasePath);
                }

                if (poison > 0)
                {
                    this._logger.LogWarning("[{Filter}] {Count} events are set aside in the poison_events table of {Path}", driverName, poison, store.DatabasePath);
                }
            }
            return store;
        }

        /// <summary>One session: opens the event stream and hands its events on until it closes or the service stops.</summary>
        private async Task RunSessionAsync(EventDispatcher dispatcher, CancellationToken ct)
        {
            Channel<EdirEvent> channel = Channel.CreateUnbounded<EdirEvent>(new UnboundedChannelOptions { SingleReader = true });
            dispatcher.StartSession();
            IAsyncDisposable stream = await this.StartStream(channel.Writer, ct);
            try
            {
                ReportGap(this._time.GetUtcNow());
                this._metrics?.SessionStarted();
                _ = this._ready.TrySetResult();

                while (await WaitForEventsAsync(channel.Reader, dispatcher, ct))
                {
                    while (!ct.IsCancellationRequested && channel.Reader.TryRead(out EdirEvent? rawEvent))
                    {
                        dispatcher.Dispatch(rawEvent);
                        dispatcher.ReleaseExpired();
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
                    dispatcher.Dispatch(rawEvent);
                }
                dispatcher.EndSession();
            }
        }

        /// <summary>
        /// Waits for the stream's next events, delivering what <paramref name="dispatcher"/> has held long enough meanwhile.
        /// False when the stream has closed. One wait on the channel at a time: a second one would cancel the first.
        /// </summary>
        private async Task<bool> WaitForEventsAsync(ChannelReader<EdirEvent> events, EventDispatcher dispatcher, CancellationToken ct)
        {
            Task<bool> ready = events.WaitToReadAsync(ct).AsTask();
            // Not when cancelled: the delay then ends at once, and the loop would run idle until the channel's wait ends too.
            while (!ready.IsCompleted && !ct.IsCancellationRequested && dispatcher.HoldWait is { } wait)
            {
                if (wait > TimeSpan.Zero)
                {
                    using CancellationTokenSource stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    _ = await Task.WhenAny(ready, Task.Delay(wait, this._time, stopWaiting.Token));
                    await stopWaiting.CancelAsync(); // events that keep coming would otherwise leave a timer each
                }
                dispatcher.ReleaseExpired();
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
        /// Stops the drivers when the service stops: their workers are cancelled at once (the events they had stay on disk
        /// for the next run), then waited for, all together, up to <see cref="CancelTimeout"/>.
        /// </summary>
        private async Task StopPipelinesAsync(List<DriverPipeline> pipelines, CancellationTokenSource workerStop)
        {
            foreach (DriverPipeline pipeline in pipelines)
            {
                pipeline.Complete();
            }

            if (!this._options.PersistPendingEvents)
            {
                foreach (DriverWorker worker in pipelines.SelectMany(static p => p.Workers))
                {
                    int dropped = worker.Pending + worker.InFlight;
                    if (dropped > 0)
                    {
                        this._logger.LogWarning("[{Filter}] Service stopping: {Count} queued or unfinished events of {Worker} are dropped (PersistPendingEvents is off)",
                            worker.DriverName, dropped, worker.Name);
                    }
                }
            }

            await workerStop.CancelAsync(); // already cancelled when the service stops; not when the monitor failed
            try
            {
                await Task.WhenAll(pipelines.Select(static p => p.Completion)).WaitAsync(this.CancelTimeout, this._time);
            }
            catch (TimeoutException)
            {
                foreach (DriverWorker worker in pipelines.SelectMany(static p => p.Workers).Where(static w => w.IsAlive))
                {
                    this._logger.LogError("[{Filter}] Worker {Name} still running {TimeoutSeconds} s after cancellation; its handler ignores the cancellation token",
                        worker.DriverName, worker.Name, this.CancelTimeout.TotalSeconds);
                }
            }

            // Together: a handler that does not end is waited for a while, which must not add up to more than a stop may take.
            await Task.WhenAll(pipelines.Select(static p => p.DisposeAsync().AsTask()));
        }
    }
}