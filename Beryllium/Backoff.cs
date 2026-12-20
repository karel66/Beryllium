namespace Beryllium
{
    /// <summary>
    /// The waits between retries of a handler call (<see cref="Handlers.RetryGate"/>), of a write-back
    /// (<see cref="Handlers.WriteBack"/>) and between event monitoring sessions (<see cref="Monitoring.EventMonitor"/>):
    /// doubling up to a maximum, each randomized by ±25 % so filters and services sharing a system do not
    /// retry in step.
    /// </summary>
    internal static class Backoff
    {
        public static readonly TimeSpan First = TimeSpan.FromSeconds(1);

        /// <summary>The next backoff: twice <paramref name="delay"/>, at most <paramref name="max"/>.</summary>
        public static TimeSpan Double(TimeSpan delay, TimeSpan max) => TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, max.Ticks));

        /// <summary><paramref name="delay"/> times 0.75 to 1.25 (<paramref name="random"/> in [0, 1)), at most <paramref name="max"/>.</summary>
        public static TimeSpan Jitter(TimeSpan delay, TimeSpan max, double random)
        {
            TimeSpan wait = TimeSpan.FromTicks((long)(delay.Ticks * (0.75 + (0.5 * Math.Clamp(random, 0, 1)))));
            return wait < max ? wait : max;
        }
    }
}