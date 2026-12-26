namespace Beryllium.API
{
    /// <summary>
    /// Receives the changes of a filter. The filter's <c>HandlerAssembly</c> setting is the full path of the
    /// assembly and its <c>HandlerClass</c> the full name of the public class implementing this. Beryllium creates one instance per filter when the service starts and keeps it
    /// across reconnects (a lost event stream does not create a new one) until the service stops or an administrator pauses
    /// the handlers to replace their files; a resume creates a new one. Its
    /// constructor may take <c>ILogger&lt;T&gt;</c>, <c>ILoggerFactory</c>, <c>TimeProvider</c>, <c>IConfiguration</c> (all settings),
    /// <c>IConfigurationSection</c> (the filter's own section, <c>Beryllium:Filters:N</c>, where a handler can keep its
    /// own settings), <see cref="IDirectoryReader"/> (to read other attributes of the changed entry, or other entries) and
    /// <see cref="IIdGenerator"/> (to get unique IDs). If it implements <see cref="IDisposable"/> or <see cref="IAsyncDisposable"/>, it is disposed when
    /// the service stops or the handlers are paused; it must then end its timers and threads, or its file stays locked.
    /// <para>
    /// The filter's workers call it in parallel, one change per entry at a time and in that entry's order, so an
    /// instance must be thread-safe when the filter has more than one worker. A change counts as delivered when the
    /// task completes; until then it stays in the pending-events store and may be handed over again after a restart or a pause
    /// (<see cref="DirectoryChangeEvent.DeliveryId"/> stays the same, so repeats can be recognised).
    /// </para>
    /// <para>
    /// <c>NullDriverBase</c> in Beryllium.Drivers implements this with a method per event type, and
    /// <see cref="SourceChanges"/> builds the records to return, with or without it.
    /// </para>
    /// </summary>
    public interface IDirectoryChangeHandler
    {
        /// <summary>
        /// Handles <paramref name="change"/>. Returns the change records to write back to eDirectory as the
        /// WriterAccount, or null (or a response with no records) to write nothing. A record constructor that throws
        /// (a blank DN, a modification without values) counts like any other exception. Throw
        /// <see cref="TransientHandlerException"/> when the change should be tried again later (a system the handler
        /// talks to is down); any other exception is logged and the change is dropped, unless the token is cancelled.
        /// <paramref name="cancellationToken"/> is cancelled when the service stops or the handlers are paused; the
        /// change is then handed over again after the restart or resume.
        /// </summary>
        Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken);
    }
}