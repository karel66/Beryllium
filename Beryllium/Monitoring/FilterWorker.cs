using System.Threading.Channels;

using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// One of a filter's delivery workers: an async loop with its own queue, sharing the filter's handler. It runs for as
    /// long as the service, across reconnects of the event stream. It gets
    /// events that have passed the filter check (<see cref="FilterChecker"/>), builds the change and calls the handler, one
    /// event at a time and in event order. It holds no LDAP connection, so a handler retrying for hours costs nothing on
    /// the directory side. A slow handler only delays its own filter (with more workers, its own lane). With a
    /// <see cref="EventSpool"/>, each event is saved before it is queued and deleted once the handler has returned, so
    /// events not handled yet survive a restart.
    ///
    /// Unlike <see cref="FilterChecker"/> it needs no thread of its own: handlers are async, so a worker waiting on a slow
    /// handler holds no thread.
    /// </summary>
    /// <param name="stop">Cancelled to stop the worker (the service stops).</param>
    /// <param name="spool">Keeps the filter's events on disk until handled (null: in memory only).</param>
    /// <param name="lane">This worker's lane (0-based) when the filter has <paramref name="lanes"/> workers (see <see cref="FilterGroup"/>).</param>
    /// <param name="time">For the pause after a fault of the worker itself.</param>
    internal sealed class FilterWorker(MonitoredSearch filter, IFilterHandler handler, ILogger logger, CancellationTokenSource stop,
        EventSpool? spool = null, int lane = 0, int lanes = 1, TimeProvider? time = null) : IDisposable
    {
        /// <summary>The longest pause after faults of the worker itself, one after another.</summary>
        internal static readonly TimeSpan MaxFaultPause = TimeSpan.FromMinutes(1);

        private readonly MonitoredSearch _filter = filter;
        private readonly IFilterHandler _handler = handler;
        private readonly ILogger _logger = logger;
        private readonly CancellationTokenSource _stop = stop;
        private readonly TimeProvider _time = time ?? TimeProvider.System;
        private readonly EventSpool? _spool = spool;
        private readonly Channel<PendingEvent> _queue = Channel.CreateUnbounded<PendingEvent>(new UnboundedChannelOptions { SingleReader = true });
        private int _pending; // the single-reader channel cannot count its items
        private Task? _run;
        private volatile bool _spoolFailing; // set on the spool's writer thread

        /// <summary>The filter's name, with the lane number (users #2) when the filter has more than one worker.</summary>
        public string Name { get; } = lanes > 1 ? $"{filter.Name} #{lane + 1}" : filter.Name;

        /// <summary>The filter's own name, which log lines carry as {Filter} so they reach its trace file.</summary>
        public string FilterName => this._filter.Name;

        public IFilterHandler Handler => this._handler;

        /// <summary>The last fault of the worker itself, if any; the worker goes on after one (handler errors are logged and are not faults).</summary>
        public Exception? Fault { get; private set; }

        /// <summary>Completes when the worker has stopped; completed at once for a worker that was never started. Never faults.</summary>
        public Task Completion => this._run ?? Task.CompletedTask;

        /// <summary>True while the worker runs (started and not finished yet).</summary>
        public bool IsAlive => this._run is { IsCompleted: false };

        /// <summary>Queues a change without a filter check (taken as matching), saving it first.</summary>
        public void Post(EdirEvent e, ClassifiedEvent change) => Post(PendingEvent.From(e, change, DateTimeOffset.UtcNow));

        /// <summary>
        /// Queues an event that passed the filter check once it is saved (as checked): a new event gets a row, one read
        /// back unchecked has its row marked checked. Runs on a filter checker and does not wait for the disk: the spool's
        /// writer queues the event when its batch is committed, so events keep their order and a burst costs one flush. One
        /// read back already checked needs no write, but still goes through the writer, behind the events before it.
        /// </summary>
        public void Post(PendingEvent e)
        {
            if (this._spool is null)
            {
                Enqueue(e);
                return;
            }
            if (e.Sequence > 0 && e.Checked)
            {
                this._spool.After(e, Enqueue);
            }
            else if (e.Sequence == 0)
            {
                this._spool.Add(e with { Checked = true }, Saved, ex => NotSaved(e, ex));
            }
            else
            {
                this._spool.Update(e with { Checked = true }, Saved, ex => NotSaved(e, ex));
            }
        }

        private void Saved(PendingEvent e)
        {
            if (this._spoolFailing)
            {
                this._spoolFailing = false;
                this._logger.LogInformation("[{Filter}] Pending events are saved to {Path} again", this._filter.Name, this._spool!.Path);
            }
            Enqueue(e);
        }

        private void NotSaved(PendingEvent e, Exception ex)
        {
            // Still handled, but lost if the service stops first (or checked again, if it was on disk). Logged once
            // until saving works again.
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
            if (Write(e))
            {
                return;
            }
            // The worker is stopping (the service stops while a check finishes).
            if (e.Sequence > 0)
            {
                this._logger.LogDebug("[{Filter}] {Type} on {Dn} is kept on disk for the next run", this.Name, e.TypeName, e.Change.Dn);
            }
            else
            {
                this._logger.LogWarning("[{Filter}] {Type} on {Dn} is dropped: the worker is stopping and it could not be saved", this.Name, e.TypeName, e.Change.Dn);
            }
        }

        /// <summary>
        /// Queues the events left in the spool by an earlier session or run, ahead of new ones, as they are (no filter
        /// check). Call before <see cref="Start"/> and before any <see cref="Post(PendingEvent)"/>. Returns how many there were.
        /// </summary>
        public int RestorePending()
        {
            if (this._spool is null)
            {
                return 0;
            }

            List<PendingEvent> pending = this._spool.Load();
            RestorePending(pending);
            return pending.Count;
        }

        /// <summary>Queues events already loaded from the spool (by <see cref="FilterGroup"/>, which shares it between lanes).</summary>
        internal void RestorePending(IEnumerable<PendingEvent> events)
        {
            foreach (PendingEvent e in events)
            {
                _ = Write(e);
            }
        }

        public int Pending => Volatile.Read(ref this._pending);

        private bool Write(PendingEvent e)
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
                    _ = Interlocked.Decrement(ref this._pending);
                    try
                    {
                        await ProcessAsync(e, ct);
                        // Not reached when the worker is cancelled: the event stays on disk for the next run.
                        this._spool?.Remove(e);
                        pause = Backoff.First;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        // A fault of the worker itself (a handler's errors are caught in ProcessAsync). Nothing would
                        // replace a stopped worker, so the lane goes on with its next event, after a pause that grows while
                        // faults repeat. The event stays on disk and is handed over again at the next start.
                        this.Fault = ex;
                        this._logger.LogError(ex, "[{Filter}] {Worker} failed on {Type} {Dn}; going on with the next event in {PauseSeconds} s",
                            this._filter.Name, this.Name, e.TypeName, e.Change.Dn, pause.TotalSeconds);
                        await Task.Delay(pause, this._time, ct);
                        pause = Backoff.Double(pause, MaxFaultPause);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }

        private async Task ProcessAsync(PendingEvent e, CancellationToken ct)
        {
            ClassifiedEvent change = e.Change;
            DateTimeOffset detectedAt = e.ReceivedAt;
            DirectoryChangeEvent directoryChange = new(
                this._filter.Name, change.ChangeType, change.Dn, change.PreviousDn, detectedAt,
                change.Attribute is null ? [] : [change.Attribute])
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
                await this._handler.HandleAsync(directoryChange, checkpoint, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Includes a handler's own timeouts (TaskCanceledException): only the service stopping stops the worker.
                this._logger.LogError(ex, "[{Filter}] {Handler} failed for {ChangeType} {Dn}",
                    this._filter.Name, this._handler.Name, directoryChange.ChangeType, directoryChange.Dn);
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
                    this.Done = Math.Clamp(e.RecordsDone, 0, saved.Count);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    worker._logger.LogError(ex, "[{Filter}] The records saved for {Type} on {Dn} cannot be read; the handler gets the event again",
                        worker._filter.Name, e.TypeName, e.Change.Dn);
                }
            }

            public IReadOnlyList<ChangeRecord>? Records { get; }

            public int Done { get; }

            public async Task SaveAsync(IReadOnlyList<ChangeRecord> records)
            {
                PendingEvent saved = this._event with { Records = [.. records.Select(SavedRecord.From)], RecordsDone = 0 };
                try
                {
                    await this._spool.UpdateAsync(saved);
                    this._event = saved;
                }
                catch (Exception ex)
                {
                    this._worker._logger.LogWarning(ex, "[{Filter}] Cannot save the records for {Type} on {Dn} before writing them back; " +
                        "after a restart the handler gets the event again", this._worker._filter.Name, this._event.TypeName, this._event.Change.Dn);
                }
            }

            public void Waiting(int done)
            {
                if (this._event.Records is null)
                {
                    return; // not saved: nothing to go on from
                }

                this._event = this._event with { RecordsDone = done };
                _ = this._spool.Update(this._event);
            }
        }
    }
}