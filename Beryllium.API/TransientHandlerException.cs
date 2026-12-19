namespace Beryllium.API
{
    /// <summary>
    /// Thrown by an <see cref="IDirectoryChangeHandler"/> when a change could not be handled for now, for example
    /// because a system it forwards to is down. Beryllium tries the change again, waiting 1 second, then twice as long
    /// each time up to <c>Handlers:MaxRetryDelaySeconds</c> (or at least <see cref="RetryAfter"/>), for as long as it
    /// takes. Meanwhile all the filter's workers wait, so the filter's order is kept; when the wait is over, one worker
    /// tries its change first and the others go on once it gets through.
    /// </summary>
    public sealed class TransientHandlerException(string message, TimeSpan? retryAfter = null, Exception? innerException = null)
        : Exception(message, innerException)
    {
        /// <summary>The shortest wait before the next try, when the handler knows it (like an HTTP Retry-After).</summary>
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }
}