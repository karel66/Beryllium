namespace Beryllium.Tests
{
    internal static class TaskWait
    {
        /// <summary>True when the task completes within the timeout (for the Completion of a worker or checker).</summary>
        public static bool Within(this Task task, TimeSpan timeout) => task.Wait(timeout);
    }
}