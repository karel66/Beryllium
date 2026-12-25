namespace Beryllium.Handlers
{
    /// <summary>
    /// Circuit breaker of one <see cref="PluginFilterHandler"/>, shared by all workers (lanes) of its filter, so a handler
    /// whose downstream system is down sees one call at a time instead of every worker retrying on its own.
    /// <list type="bullet">
    /// <item><b>Closed</b>: every worker calls the handler.</item>
    /// <item><b>Open</b>: after a transient failure (<c>TransientHandlerException</c>) no worker calls it until the wait is
    /// over: 1 second, doubling up to <c>Handlers:MaxRetryDelaySeconds</c>, randomized by ±25 % (or the exception's
    /// RetryAfter, plus up to 25 %, never earlier). Workers whose calls were already under way when it opened do not double
    /// the wait, but a longer RetryAfter from one of them makes it longer: the first answer of a wave may come from a
    /// replica that asked for less than the one answering moments later.</item>
    /// <item><b>Probing</b>: when the wait is over, one worker calls with its event as a probe while the others keep
    /// waiting. Any outcome that is not transient (success, or another exception) closes the gate and lets them all go on;
    /// another transient failure opens it again with twice the wait.</item>
    /// </list>
    /// </summary>
    internal sealed class RetryGate(TimeSpan maxDelay)
    {
        private enum State { Closed, Open, Probing }

        /// <summary>The right to make one call; <see cref="IsProbe"/> when it tests whether the handler works again.</summary>
        internal readonly record struct Pass(long Generation, bool IsProbe);

        private readonly Lock _lock = new();
        private State _state;
        private long _generation; // changes on every state change, so a late answer can tell it is out of date
        private long _openUntilTimestamp; // of the TimeProvider
        private long _openedFromGeneration = -1; // generation of the passes under way when the gate last opened
        private TimeSpan _openedWithBackoff; // backoff delay it opened with
        private TimeSpan _delay = Backoff.First;
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Clock of the open wait (tests).</summary>
        internal TimeProvider Time { get; set; } = TimeProvider.System;

        /// <summary>Random number in [0, 1) for the jitter (tests).</summary>
        internal Func<double> Random { get; set; } = System.Random.Shared.NextDouble;

        /// <summary>
        /// Waits until this worker may send: at once while the gate is closed; otherwise until the wait is over and this
        /// worker is the probe, or until the probe has closed the gate. Each wait goes through <paramref name="delay"/>.
        /// </summary>
        public async Task<Pass> EnterAsync(Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken)
        {
            long waitedFor = -1; // generation whose open wait this worker has already waited out
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Task wait;
                lock (this._lock)
                {
                    switch (this._state)
                    {
                        case State.Closed:
                            return new Pass(this._generation, IsProbe: false);
                        case State.Open:
                            TimeSpan remaining = this.Time.GetElapsedTime(this.Time.GetTimestamp(), this._openUntilTimestamp);
                            if (remaining <= TimeSpan.Zero || waitedFor == this._generation)
                            {
                                this._state = State.Probing;
                                Changed();
                                return new Pass(this._generation, IsProbe: true);
                            }
                            long generation = this._generation;
                            Task changed = this._changed.Task;
                            wait = WaitOpenAsync(token => delay(remaining, token), changed, () => waitedFor = generation, cancellationToken);
                            break;
                        default: // Probing: wait for its answer
                            wait = this._changed.Task.WaitAsync(cancellationToken);
                            break;
                    }
                }
                await wait;
            }
        }

        private static async Task WaitOpenAsync(Func<CancellationToken, Task> delay, Task changed, Action waitedOut, CancellationToken cancellationToken)
        {
            using CancellationTokenSource stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task waiting = delay(stopWaiting.Token);
            if (await Task.WhenAny(waiting, changed) == waiting)
            {
                await waiting; // throws when cancelled
                waitedOut();
                return;
            }
            await stopWaiting.CancelAsync(); // else its timer would run on, for up to the longest retry delay
        }

        /// <summary>
        /// The handler ended with something other than a transient failure, so it works: closes the gate.
        /// Returns true when it was not closed (the outage is over).
        /// </summary>
        public bool Succeeded()
        {
            lock (this._lock)
            {
                this._delay = Backoff.First;
                if (this._state == State.Closed)
                {
                    return false;
                }

                this._state = State.Closed;
                Changed();
                return true;
            }
        }

        /// <summary>
        /// A transient failure of a request sent with <paramref name="pass"/>: opens the gate, unless another worker has
        /// already done so since that request was sent. A request of the wave that opened it can still make the wait
        /// longer (never shorter) with its RetryAfter, without doubling the backoff. Returns how long the gate stays open
        /// from now.
        /// </summary>
        public TimeSpan Failed(Pass pass, TimeSpan? retryAfter)
        {
            lock (this._lock)
            {
                if (pass.Generation != this._generation)
                {
                    if (this._state == State.Open && pass.Generation == this._openedFromGeneration && retryAfter is not null)
                    {
                        long until = this.Time.GetTimestamp() + Ticks(Jittered(this._openedWithBackoff, retryAfter));
                        if (until > this._openUntilTimestamp)
                        {
                            this._openUntilTimestamp = until;
                            Changed(); // workers already waiting wait again, for the longer time
                        }
                    }
                    return this._state == State.Open ? Remaining() : TimeSpan.Zero; // already opened (or closed) since
                }

                TimeSpan wait = Jittered(this._delay, retryAfter);
                this._openUntilTimestamp = this.Time.GetTimestamp() + Ticks(wait);
                this._state = State.Open;
                this._openedFromGeneration = pass.Generation;
                this._openedWithBackoff = this._delay;
                this._delay = Backoff.Double(this._delay, maxDelay);
                Changed();
                return wait;
            }
        }

        private long Ticks(TimeSpan wait) => (long)(wait.TotalSeconds * this.Time.TimestampFrequency);

        /// <summary>
        /// The request of <paramref name="pass"/> ended without an answer to judge (the worker was stopped): if it was the
        /// probe, another worker probes at once.
        /// </summary>
        public void Abandoned(Pass pass)
        {
            lock (this._lock)
            {
                if (!pass.IsProbe || this._state != State.Probing || pass.Generation != this._generation)
                {
                    return;
                }

                this._state = State.Open;
                this._openUntilTimestamp = this.Time.GetTimestamp();
                Changed();
            }
        }

        /// <summary>True while workers are held back.</summary>
        public bool IsOpen
        {
            get
            {
                lock (this._lock)
                {
                    return this._state != State.Closed;
                }
            }
        }

        private TimeSpan Remaining()
        {
            TimeSpan remaining = this.Time.GetElapsedTime(this.Time.GetTimestamp(), this._openUntilTimestamp);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        /// <summary>
        /// The backoff <paramref name="delay"/> times 0.75 to 1.25, or the handler's RetryAfter (at least the backoff)
        /// times 1 to 1.25, so the waits of filters and services sharing a downstream system drift apart. At most the maximum delay,
        /// but never earlier than the Retry-After (itself capped at the maximum).
        /// </summary>
        internal TimeSpan Jittered(TimeSpan delay, TimeSpan? retryAfter)
        {
            double random = Math.Clamp(this.Random(), 0, 1);
            if (retryAfter is not { } requested)
            {
                return Backoff.Jitter(delay, maxDelay, random);
            }
            TimeSpan atLeast = TimeSpan.FromTicks(Math.Clamp(requested.Ticks, delay.Ticks, maxDelay.Ticks));
            TimeSpan jittered = TimeSpan.FromTicks((long)(atLeast.Ticks * (1 + (0.25 * random))));
            return jittered < maxDelay ? jittered : atLeast;
        }

        private void Changed()
        {
            this._generation++;
            TaskCompletionSource old = this._changed;
            this._changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = old.TrySetResult();
        }
    }
}