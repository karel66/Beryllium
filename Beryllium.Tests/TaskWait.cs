namespace Beryllium.Tests
{
    internal static class TaskWait
    {
        /// <summary>True when the task completes within the timeout (for the Completion of a worker).</summary>
        public static bool Within(this Task task, TimeSpan timeout) => task.Wait(timeout);

        /// <summary>Waits until <paramref name="condition"/> holds, for at most 10 s; the assert after it reports what is wrong if it never does.</summary>
        public static async Task UntilAsync(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition() && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }
    }
}