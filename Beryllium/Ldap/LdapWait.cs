using Novell.Directory.Ldap;

namespace Beryllium.Ldap
{
    /// <summary>
    /// Waits for one LDAP step for at most a time limit. Novell's async methods wait for the server's answer synchronously
    /// (Monitor.Wait) before they return a task, and they ignore the cancellation token meanwhile, so the step runs on the
    /// thread pool: only then can the caller stop waiting, on timeout or when the service stops.
    /// </summary>
    internal static class LdapWait
    {
        /// <summary>
        /// Runs <paramref name="start"/> on the thread pool and waits for it, at most <paramref name="limit"/>. On timeout
        /// or cancellation the step's token is cancelled, <paramref name="giveUp"/> gets the step (to drop its connection,
        /// or close one that arrives late), its late failure is observed, and a timeout fails as an LDAP timeout with
        /// <paramref name="timeoutMessage"/>, a connection error the callers reconnect on. A step that finishes just as the
        /// wait times out counts with its own result or error, so the caller never sees a bare <see cref="TimeoutException"/>.
        /// </summary>
        public static async Task<T> LimitAsync<T>(Func<CancellationToken, Task<T>> start, TimeSpan limit, TimeProvider time,
            string timeoutMessage, Action<Task<T>>? giveUp, CancellationToken ct)
        {
            using CancellationTokenSource abandon = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken token = abandon.Token;
            Task<T> step = Task.Run(() => start(token), CancellationToken.None);
            try
            {
                return await step.WaitAsync(limit, time, ct);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                if (step.IsCompleted && !ct.IsCancellationRequested)
                {
                    return await step; // finished meanwhile, or failed with its own cancellation
                }

                await abandon.CancelAsync();
                giveUp?.Invoke(step);
                _ = step.ContinueWith(static t => t.Exception, TaskScheduler.Default);
                if (ex is TimeoutException)
                {
                    throw new LdapException(timeoutMessage, LdapException.LdapTimeout, timeoutMessage);
                }
                throw;
            }
        }

        /// <inheritdoc cref="LimitAsync{T}"/>
        public static Task LimitAsync(Func<CancellationToken, Task> start, TimeSpan limit, TimeProvider time,
            string timeoutMessage, Action<Task>? giveUp, CancellationToken ct) =>
            LimitAsync(async token =>
            {
                await start(token);
                return true;
            }, limit, time, timeoutMessage, giveUp, ct);
    }
}