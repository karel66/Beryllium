using Beryllium.Monitoring;

namespace Beryllium.Tests
{
    /// <summary>Saves that wait until the event is on disk, for tests; the service never waits for the disk to save an event.</summary>
    internal static class SpoolShortcuts
    {
        /// <summary>Returns the event with its sequence number. Throws IOException on failure.</summary>
        public static PendingEvent Add(this EventSpool spool, PendingEvent e)
        {
            TaskCompletionSource<PendingEvent> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            spool.Add(e, done.SetResult, done.SetException);
            return done.Task.GetAwaiter().GetResult();
        }

        /// <summary>Saves a row as it is, readable or not, and returns its sequence number.</summary>
        public static long Insert(this SpoolStore store, string filterName, string body)
        {
            TaskCompletionSource<long> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Insert(filterName, body, done.SetResult, done.SetException);
            return done.Task.GetAwaiter().GetResult();
        }
    }
}