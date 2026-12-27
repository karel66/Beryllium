using Beryllium.API;

namespace Beryllium.Handlers
{
    /// <summary>
    /// What a driver's workers call for as long as the service runs, around the driver's handler, which a pause takes away
    /// and a resume replaces. A worker with an event waits in here during a pause, so its queue, the event stream and
    /// pending.db go on as usual, and the event it holds stays the first one handed to the new handler.
    ///
    /// A handler taken away can be unloaded only when nothing refers to it any more. So nothing here keeps the handler, its
    /// type or an exception of it: waiting is done in methods that never see it.
    /// </summary>
    public sealed class PausableHandler : IDriverHandler
    {
        private readonly string _driverName;
        private readonly ILogger _logger;
        private readonly TimeProvider _time;
        private readonly Lock _lock = new();
        private HandlerInUse? _current; // null while paused, and once disposed
        private TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _ended = Task.CompletedTask; // the handlers taken away so far have ended their calls and are disposed
        private bool _disposed;

        public PausableHandler(string driverName, IDriverHandler handler, ILogger logger, TimeProvider? time = null)
        {
            this._driverName = driverName;
            this._logger = logger;
            this._time = time ?? TimeProvider.System;
            this._current = new HandlerInUse(handler);
            this.Name = handler.Name;
        }

        /// <summary>How long a stop waits for handlers that are still in a call, or were taken away before it (tests).</summary>
        internal TimeSpan EarlierTimeout { get; init; } = TimeSpan.FromSeconds(5);

        /// <summary>The handler in use, or during a pause the last one.</summary>
        public string Name { get; private set; }

        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) => HandleAsync(change, null, cancellationToken);

        /// <summary>
        /// Hands the change to the handler in use, waiting for one during a pause. When a pause interrupts the call, the next
        /// handler gets the change again, marked as <see cref="DirectoryChangeEvent.Replayed"/>; if the first one had
        /// already returned its records and they were saved, the checkpoint makes the next one only finish writing them back.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The driver has ended.</exception>
        public async Task HandleAsync(DirectoryChangeEvent change, IWriteBackCheckpoint? checkpoint, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task resumed;
                cancellationToken.ThrowIfCancellationRequested(); // first: a worker that is stopped keeps its event
                lock (this._lock)
                {
                    ObjectDisposedException.ThrowIf(this._disposed, this); // no handler will come any more
                    resumed = this._current is null ? this._resumed.Task : Task.CompletedTask;
                }
                await resumed.WaitAsync(cancellationToken);

                switch (await TryCallAsync(change, checkpoint, cancellationToken))
                {
                    case CallResult.Done:
                        return;
                    case CallResult.Interrupted:
                        change = change with { Replayed = true };
                        break;
                    case CallResult.NoHandler: // paused again since
                    default:
                        break;
                }
            }
        }

        private enum CallResult
        {
            NoHandler,
            Done,
            Interrupted,
        }

        /// <summary>One call of the handler in use. A method of its own, so that a worker waiting for a resume holds no handler.</summary>
        private async Task<CallResult> TryCallAsync(DirectoryChangeEvent change, IWriteBackCheckpoint? checkpoint, CancellationToken cancellationToken)
        {
            HandlerInUse inUse;
            lock (this._lock)
            {
                if (this._current is not { } current)
                {
                    return CallResult.NoHandler;
                }
                inUse = current;
                inUse.Calls++;
            }

            try
            {
                using CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, inUse.Paused.Token);
                await inUse.Handler.HandleAsync(change, checkpoint, either.Token);
                return CallResult.Done;
            }
            // Whatever the handler throws once it is cancelled: it did not finish. A stop of the service goes through.
            catch (Exception) when (inUse.Paused.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return CallResult.Interrupted;
            }
            finally
            {
                bool last;
                lock (this._lock)
                {
                    last = --inUse.Calls == 0 && inUse.TakenAway;
                }
                if (last)
                {
                    // Not waited for: a disposal that hangs must not keep the worker from the next handler.
                    _ = Task.Run(() => DisposeAsync(inUse));
                }
            }
        }

        /// <summary>
        /// Takes the handler away: no new calls, and those under way are cancelled. True once they have ended and the handler
        /// is disposed; false when one goes on after <paramref name="timeout"/> (the handler is then disposed when it ends).
        /// During a pause it only waits for that again.
        /// </summary>
        public Task<bool> PauseAsync(TimeSpan timeout)
        {
            _ = TakeAway();
            return WaitForEndedAsync(timeout);
        }

        /// <summary>Whether every handler taken away so far ends its calls and is disposed within <paramref name="timeout"/>.</summary>
        private async Task<bool> WaitForEndedAsync(TimeSpan timeout)
        {
            Task ended;
            lock (this._lock)
            {
                ended = this._ended;
            }
            try
            {
                await ended.WaitAsync(timeout, this._time);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        /// <summary>Returns the disposal of the handler when it is idle; one still in a call is not waited for.</summary>
        private Task TakeAway()
        {
            HandlerInUse? inUse;
            bool idle;
            lock (this._lock)
            {
                inUse = this._current;
                if (inUse is null)
                {
                    return Task.CompletedTask;
                }
                this._current = null;
                if (!this._disposed)
                {
                    this._resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                // An earlier one may still be in a call. Those that have ended are not kept: every pause would add one.
                this._ended = this._ended.IsCompleted ? inUse.Ended.Task : Task.WhenAll(this._ended, inUse.Ended.Task);
                inUse.TakenAway = true;
                idle = inUse.Calls == 0;
            }

            // On another thread: what the handler registered for the cancellation, or its disposal, may take its time.
            _ = Task.Run(async () =>
            {
                try
                {
                    await inUse.Paused.CancelAsync();
                }
                catch (AggregateException ex)
                {
                    this._logger.LogError("[{Filter}] {Handler} failed while its calls were cancelled: {Failure}", this._driverName, inUse.Handler.Name, ex.Message);
                }
                if (idle)
                {
                    await DisposeAsync(inUse);
                }
            });
            return idle ? inUse.Ended.Task : Task.CompletedTask;
        }

        /// <summary>The driver's changes go to <paramref name="handler"/> from now on, first those that waited for it.</summary>
        public async ValueTask ResumeAsync(IDriverHandler handler)
        {
            bool taken;
            lock (this._lock)
            {
                taken = !this._disposed && this._current is null;
                if (taken)
                {
                    this._current = new HandlerInUse(handler);
                    this.Name = handler.Name;
                    this._resumed.SetResult();
                }
            }
            if (!taken) // the service is stopping
            {
                await DisposeAsync(new HandlerInUse(handler));
            }
        }

        /// <summary>Disposes the handler, after its calls.</summary>
        private async Task DisposeAsync(HandlerInUse inUse)
        {
            await DisposeAsync(inUse.Handler, this._driverName, this._logger);
            _ = inUse.Ended.TrySetResult();
        }

        /// <summary>
        /// Disposes a driver's handler. An error of it is logged, not thrown: it must not keep the other drivers from
        /// pausing, or the service from stopping.
        /// </summary>
        internal static async Task DisposeAsync(IDriverHandler handler, string driverName, ILogger logger)
        {
            try
            {
                await handler.DisposeAsync();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[{Filter}] {Handler} failed while it was disposed", driverName, handler.Name);
            }
        }

        /// <summary>
        /// The driver ends: its workers have stopped, or are stuck in a call. Waits for the handler in use to be disposed, but
        /// only <see cref="EarlierTimeout"/> when a worker is stuck in it, and for those taken away before: one that hangs
        /// must not keep pending.db from closing. A handler is never disposed under a call.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            lock (this._lock)
            {
                this._disposed = true;
            }
            await TakeAway();
            if (!await WaitForEndedAsync(this.EarlierTimeout))
            {
                this._logger.LogWarning("[{Filter}] A handler is still in a call or being disposed, perhaps one that was replaced; the service stops without waiting for it",
                    this._driverName);
            }
        }

        /// <summary>A handler and its calls. The counts are read and written under the lock.</summary>
        private sealed class HandlerInUse(IDriverHandler handler)
        {
            public IDriverHandler Handler { get; } = handler;

            public CancellationTokenSource Paused { get; } = new();

            public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int Calls { get; set; }

            public bool TakenAway { get; set; }
        }
    }
}