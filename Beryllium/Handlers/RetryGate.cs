namespace Beryllium.Handlers;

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
    private long _openUntil; // TimeProvider timestamp
    private long _openedFrom = -1; // generation of the passes under way when the gate last opened
    private TimeSpan _openedWith; // backoff delay it opened with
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
            lock (_lock)
            {
                switch (_state)
                {
                    case State.Closed:
                        return new Pass(_generation, IsProbe: false);
                    case State.Open:
                        var remaining = Time.GetElapsedTime(Time.GetTimestamp(), _openUntil);
                        if (remaining <= TimeSpan.Zero || waitedFor == _generation)
                        {
                            _state = State.Probing;
                            Changed();
                            return new Pass(_generation, IsProbe: true);
                        }
                        long generation = _generation;
                        var changed = _changed.Task;
                        wait = WaitOpenAsync(delay(remaining, cancellationToken), changed, () => waitedFor = generation);
                        break;
                    default: // Probing: wait for its answer
                        wait = _changed.Task.WaitAsync(cancellationToken);
                        break;
                }
            }
            await wait;
        }
    }

    private static async Task WaitOpenAsync(Task delay, Task changed, Action waitedOut)
    {
        if (await Task.WhenAny(delay, changed) == delay)
        {
            await delay; // throws when cancelled
            waitedOut();
        }
    }

    /// <summary>
    /// The handler ended with something other than a transient failure, so it works: closes the gate.
    /// Returns true when it was not closed (the outage is over).
    /// </summary>
    public bool Succeeded()
    {
        lock (_lock)
        {
            _delay = Backoff.First;
            if (_state == State.Closed)
            {
                return false;
            }

            _state = State.Closed;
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
        lock (_lock)
        {
            if (pass.Generation != _generation)
            {
                if (_state == State.Open && pass.Generation == _openedFrom && retryAfter is not null)
                {
                    long until = Time.GetTimestamp() + Ticks(Jittered(_openedWith, retryAfter));
                    if (until > _openUntil)
                    {
                        _openUntil = until;
                        Changed(); // workers already waiting wait again, for the longer time
                    }
                }
                return _state == State.Open ? Remaining() : TimeSpan.Zero; // already opened (or closed) since
            }

            var wait = Jittered(_delay, retryAfter);
            _openUntil = Time.GetTimestamp() + Ticks(wait);
            _state = State.Open;
            _openedFrom = pass.Generation;
            _openedWith = _delay;
            _delay = Backoff.Double(_delay, maxDelay);
            Changed();
            return wait;
        }
    }

    private long Ticks(TimeSpan wait) => (long)(wait.TotalSeconds * Time.TimestampFrequency);

    /// <summary>
    /// The request of <paramref name="pass"/> ended without an answer to judge (the worker was stopped): if it was the
    /// probe, another worker probes at once.
    /// </summary>
    public void Abandoned(Pass pass)
    {
        lock (_lock)
        {
            if (!pass.IsProbe || _state != State.Probing || pass.Generation != _generation)
            {
                return;
            }

            _state = State.Open;
            _openUntil = Time.GetTimestamp();
            Changed();
        }
    }

    /// <summary>True while workers are held back.</summary>
    public bool IsOpen
    {
        get { lock (_lock)
            {
                return _state != State.Closed;
            }
        }
    }

    private TimeSpan Remaining()
    {
        var remaining = Time.GetElapsedTime(Time.GetTimestamp(), _openUntil);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// The backoff <paramref name="delay"/> times 0.75 to 1.25, or the handler's RetryAfter (at least the backoff)
    /// times 1 to 1.25, so the waits of filters and services sharing a downstream system drift apart. At most the maximum delay,
    /// but never earlier than the Retry-After (itself capped at the maximum).
    /// </summary>
    internal TimeSpan Jittered(TimeSpan delay, TimeSpan? retryAfter)
    {
        double r = Math.Clamp(Random(), 0, 1);
        if (retryAfter is not { } ra)
        {
            return Backoff.Jitter(delay, maxDelay, r);
        }
        var asked = TimeSpan.FromTicks(Math.Clamp(ra.Ticks, delay.Ticks, maxDelay.Ticks));
        var later = TimeSpan.FromTicks((long)(asked.Ticks * (1 + 0.25 * r)));
        return later < maxDelay ? later : asked;
    }

    private void Changed()
    {
        _generation++;
        var old = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.TrySetResult();
    }
}