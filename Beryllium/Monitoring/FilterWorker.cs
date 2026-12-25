using System.Threading.Channels;

using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Options;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// One of a filter's delivery workers: an async loop with its own queue, sharing the filter's handler. It runs for as
    /// long as the service, across reconnects of the event stream. It gets the events its filter takes
    /// (<see cref="FilterPipeline.Accepts"/>), builds the change and calls the handler, one event at a time and in event
    /// order. It holds no LDAP connection, so a handler retrying for hours costs nothing on the directory side. A slow handler only delays its own filter (with more workers, its own lane). With a
    /// <see cref="EventSpool"/>, each event is saved before it is queued and deleted once the handler has returned, so
    /// events not handled yet survive a restart.
    ///
    /// It needs no thread of its own: handlers are async, so a worker waiting on a slow handler holds no thread.
    /// </summary>
    /// <param name="stop">Cancelled to stop the worker (the service stops).</param>
    /// <param name="spool">Keeps the filter's events on disk until handled (null: in memory only).</param>
    /// <param name="lane">This worker's lane (0-based) when the filter has <paramref name="lanes"/> workers (see <see cref="FilterPipeline"/>).</param>
    /// <param name="time">For the pause after a fault of the worker itself.</param>
    internal sealed class FilterWorker(FilterOptions filter, IFilterHandler handler, ILogger logger, CancellationTokenSource stop,
        EventSpool? spool = null, int lane = 0, int lanes = 1, TimeProvider? time = null) : IDisposable
    {
        /// <summary>The longest pause after faults of the worker itself, one after another.</summary>
        internal static readonly TimeSpan MaxFaultPause = TimeSpan.FromMinutes(1);

        private readonly FilterOptions _filter = filter;
        private readonly IFilterHandler _handler = handler;
        private readonly ILogger _logger = logger;
        private readonly CancellationTokenSource _stop = stop;
        private readonly TimeProvider _time = time ?? TimeProvider.System;
        private readonly EventSpool? _spool = spool;
        private readonly Channel<PendingEvent> _queue = Channel.CreateUnbounded<PendingEvent>(new UnboundedChannelOptions { SingleReader = true });
        private int _pending; // the single-reader channel cannot count its items
        private int _inFlight;
        private Task? _run;
        private volatile bool _spoolFailing; // set on the spool's writer thread

        /// <summary>The filter's name, with the lane number (users #2) when the filter has more than one worker.</summary>
        public string Name { get; } = lanes > 1 ? $"{filter.Name} #{lane + 1}" : filter.Name;

        /// <summary>The filter's own name, which log lines carry as {Filter} so they reach its trace file.</summary>
        public string FilterName => this._filter.Name;

        /// <summary>The last fault of the worker itself, if any; the worker goes on after one (handler errors are logged and are not faults).</summary>
        public Exception? Fault { get; private set; }

        /// <summary>Completes when the worker has stopped; completed at once for a worker that was never started. Never faults.</summary>
        public Task Completion => this._run ?? Task.CompletedTask;

        /// <summary>True while the worker runs (started and not finished yet).</summary>
        public bool IsAlive => this._run is { IsCompleted: false };

        /// <summary>
        /// Queues an event once it is saved. Runs on the event reader and does not wait for the disk: the spool's writer
        /// queues the event when its batch is committed, so events keep their order and a burst costs one flush. One read
        /// back from disk needs no write, but still goes through the writer, behind the events before it.
        /// </summary>
        public void Post(PendingEvent e)
        {
            if (this._spool is null)
            {
                Enqueue(e);
                return;
            }
            if (e.Sequence > 0)
            {
                this._spool.AfterCommitted(e, Enqueue);
            }
            else
            {
                this._spool.Add(e, EnqueueAfterSave, ex => EnqueueAfterSaveFailure(e, ex));
            }
        }

        private void EnqueueAfterSave(PendingEvent e)
        {
            if (this._spoolFailing)
            {
                this._spoolFailing = false;
                this._logger.LogInformation("[{Filter}] Pending events are saved to {Path} again", this._filter.Name, this._spool!.Path);
            }
            Enqueue(e);
        }

        private void EnqueueAfterSaveFailure(PendingEvent e, Exception ex)
        {
            // Still handled, but lost if the service stops first. Logged once until saving works again.
            if (!this._spoolFailing)
            {
                this._logger.LogError(ex, "[{Filter}] Cannot save events to {Path}; they are kept in memory only until saving works again",
                    this._filter.Name, this._spool!.Path);
            }

            this._spoolFailing = true;
            Enqueue(e);
        }

        private void Enqueue(PendingEvent e)
        {
            if (TryQueue(e))
            {
                return;
            }
            // The worker is stopping (the service stops).
            if (e.Sequence > 0)
            {
                this._logger.LogDebug("[{Filter}] {Type} on {Dn} is kept on disk for the next run", this._filter.Name, e.TypeName, e.Change.Dn);
            }
            else
            {
                this._logger.LogWarning("[{Filter}] {Type} on {Dn} is dropped: the worker is stopping and it could not be saved", this._filter.Name, e.TypeName, e.Change.Dn);
            }
        }

        /// <summary>Events queued, without the one being handled (<see cref="InFlight"/>).</summary>
        public int Pending => Volatile.Read(ref this._pending);

        /// <summary>1 while an event is with the handler, waiting for a retry included, or was when the worker was stopped; else 0.</summary>
        public int InFlight => Volatile.Read(ref this._inFlight);

        private bool TryQueue(PendingEvent e)
        {
            _ = Interlocked.Increment(ref this._pending);
            if (this._queue.Writer.TryWrite(e))
            {
                return true;
            }

            _ = Interlocked.Decrement(ref this._pending);
            return false;
        }

        public void Start() => this._run = Task.Run(RunAsync);

        /// <summary>
        /// No more events; the worker finishes the queued ones and stops. Events posted before still waiting for their
        /// commit are queued first.
        /// </summary>
        public void Complete()
        {
            this._spool?.Flush(); // events posted so far are saved and queued first
            _ = this._queue.Writer.TryComplete();
        }

        private async Task RunAsync()
        {
            CancellationToken ct = this._stop.Token;
            TimeSpan pause = Backoff.First;
            try
            {
                await foreach (PendingEvent e in this._queue.Reader.ReadAllAsync(ct))
                {
                    Volatile.Write(ref this._inFlight, 1); // before it leaves Pending, so it is always counted
                    _ = Interlocked.Decrement(ref this._pending);
                    try
                    {
                        await ProcessAsync(e, ct);
                        Volatile.Write(ref this._inFlight, 0);
                        // Not reached when the worker is cancelled: the event stays on disk for the next run.
                        this._spool?.Remove(e);
                        pause = Backoff.First;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        // A fault of the worker itself (a handler's errors are caught in ProcessAsync). Nothing would
                        // replace a stopped worker, so the lane goes on with its next event, after a pause that grows while
                        // faults repeat. The event stays on disk and is handed over again at the next start.
                        Volatile.Write(ref this._inFlight, 0);
                        this.Fault = ex;
                        this._logger.LogError(ex, "[{Filter}] {Worker} failed on {Type} {Dn}; going on with the next event in {PauseSeconds} s",
                            this._filter.Name, this.Name, e.TypeName, e.Change.Dn, pause.TotalSeconds);
                        await Task.Delay(pause, this._time, ct);
                        pause = Backoff.Double(pause, MaxFaultPause);
                    }
                }
            }
            catch (Exception ex) when (ct.IsCancellationRequested)
            {
                // Whatever the error is: the event was not finished, so it stays on disk for the next run.
                if (ex is not OperationCanceledException)
                {
                    this._logger.LogInformation("[{Filter}] {Worker} was stopped during an event, which failed ({Failure})", this._filter.Name, this.Name, ex.Message);
                }
            }
        }

        private async Task ProcessAsync(PendingEvent e, CancellationToken ct)
        {
            ClassifiedEvent classified = e.Change;
            DateTimeOffset detectedAt = e.ReceivedAt;
            DirectoryChangeEvent change = new(
                this._filter.Name, classified.ChangeType, classified.Dn, classified.PreviousDn, detectedAt,
                classified.Attribute is null ? [] : [classified.Attribute])
            {
                EventType = e.TypeName,
                DeliveryId = e.DeliveryId,
                EventId = e.Timestamp?.ToString(),
                EventTime = e.Timestamp?.Time,
                ChangeTime = e.Timestamp is { } ts && EventClassifier.TimestampIsChangeTime(e.EventType) ? ts.Time : detectedAt,
                Perpetrator = e.Perpetrator,
                ObjectClass = e.ClassId,
                Syntax = e.Syntax,
                Replayed = e.Replayed,
            };

            try
            {
                SpoolCheckpoint? checkpoint = this._spool is { } spool && e.Sequence > 0 ? new SpoolCheckpoint(this, spool, e) : null;
                await this._handler.HandleAsync(change, checkpoint, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Includes a handler's own timeouts (TaskCanceledException): only the service stopping stops the worker. An error
                // during a stop may come from the stop, so it goes on to RunAsync, which keeps the event.
                this._logger.LogError(ex, "[{Filter}] {Handler} failed for {ChangeType} {Dn}",
                    this._filter.Name, this._handler.Name, change.ChangeType, change.Dn);
            }
        }

        public void Dispose() => this._queue.Writer.TryComplete();

        /// <summary>An event's write-back kept in its pending.db row (see <see cref="PendingEvent.Records"/>).</summary>
        private sealed class SpoolCheckpoint : IWriteBackCheckpoint
        {
            private readonly FilterWorker _worker;
            private readonly EventSpool _spool;
            private PendingEvent _event;

            public SpoolCheckpoint(FilterWorker worker, EventSpool spool, PendingEvent e)
            {
                this._worker = worker;
                this._spool = spool;
                this._event = e;
                if (e.Records is not { Count: > 0 } saved)
                {
                    return;
                }

                try
                {
                    this.Records = [.. saved.Select(static r => r.ToRecord())];
                    this.CompletedCount = Math.Clamp(e.RecordsDone, 0, saved.Count);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    worker._logger.LogError(ex, "[{Filter}] The records saved for {Type} on {Dn} cannot be read; the handler gets the event again",
                        worker._filter.Name, e.TypeName, e.Change.Dn);
                }
            }

            /// <summary>Those read back from disk, or saved by this run: a pause of the handlers may interrupt their write-back.</summary>
            public IReadOnlyList<ChangeRecord>? Records { get; private set; }

            public int CompletedCount { get; private set; }

            public async Task SaveAsync(IReadOnlyList<ChangeRecord> records)
            {
                PendingEvent saved = this._event with { Records = [.. records.Select(SavedRecord.From)], RecordsDone = 0 };
                try
                {
                    await this._spool.UpdateAsync(saved);
                    this._event = saved;
                    this.Records = [.. records];
                    this.CompletedCount = 0;
                }
                catch (Exception ex)
                {
                    this._worker._logger.LogWarning(ex, "[{Filter}] Cannot save the records for {Type} on {Dn} before writing them back; " +
                        "after a restart the handler gets the event again", this._worker._filter.Name, this._event.TypeName, this._event.Change.Dn);
                }
            }

            public void RecordProgress(int completedCount)
            {
                if (this._event.Records is null)
                {
                    return; // not saved: nothing to go on from
                }

                this._event = this._event with { RecordsDone = completedCount };
                this.CompletedCount = completedCount;
                this._spool.SaveProgress(this._event, completedCount);
            }
        }
    }
}