using Microsoft.Extensions.Time.Testing;

namespace Beryllium.Tests.Doubles
{
    /// <summary>
    /// A FakeTimeProvider that tells when code under test has started to wait: advancing the time before the wait's timer
    /// exists would not end the wait.
    /// </summary>
    internal sealed class WatchedTimeProvider : FakeTimeProvider
    {
        private readonly List<TimeSpan> _timers = [];

        /// <summary>A change of the system clock: it moves the time of day only, not timestamps or timers (as AdjustTime does).</summary>
        public TimeSpan ClockChange { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + this.ClockChange;

        public override long GetTimestamp() => base.GetUtcNow().Ticks; // the base class takes GetUtcNow, with the clock change

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ITimer timer = base.CreateTimer(callback, state, dueTime, period);
            lock (this._timers)
            {
                this._timers.Add(dueTime);
            }
            return timer;
        }

        /// <summary>Waits until <paramref name="count"/> timers for <paramref name="dueTime"/> have been started, since the start.</summary>
        public async Task WaitForTimerAsync(TimeSpan dueTime, int count = 1)
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            while (this.Started(dueTime) < count)
            {
                await Task.Delay(5, limit.Token);
            }
        }

        private int Started(TimeSpan dueTime)
        {
            lock (this._timers)
            {
                return this._timers.Count(t => t == dueTime);
            }
        }
    }
}