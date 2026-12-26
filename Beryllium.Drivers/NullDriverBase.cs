using Beryllium.API;

namespace Beryllium.Drivers
{
    /// <summary>
    /// A base for handlers: override the method of each event type to act on (the others do nothing), and change
    /// eDirectory with the <see cref="SourceChanges"/> it gets. What <see cref="IDirectoryChangeHandler"/> says of a handler's
    /// constructor, parallel calls and disposal holds here too.
    /// <para>
    /// The changes are collected and applied as the WriterAccount after the event method is done; so a handler does not
    /// see whether a write succeeded, and an event method that throws writes nothing. Each event has its own
    /// <c>SourceChanges</c>; do not keep it for later: once the method is done, it takes no more changes.
    /// </para>
    /// </summary>
    public abstract class NullDriverBase : IDirectoryChangeHandler
    {
        /// <summary>
        /// Calls the method for the type of <paramref name="change"/> and returns the changes it made, or null when there are
        /// none. Beryllium calls this; a handler overrides the event methods.
        /// </summary>
        public async Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(change);
            SourceChanges source = new(change.Dn);
            try
            {
                await (change.ChangeType switch
                {
                    DirectoryChangeType.Add => OnAdd(change, source, cancellationToken),
                    DirectoryChangeType.Modify => OnModify(change, source, cancellationToken),
                    DirectoryChangeType.Delete => OnDelete(change, source, cancellationToken),
                    DirectoryChangeType.ModDn => OnModDn(change, source, cancellationToken),
                    DirectoryChangeType.PasswordChange => OnPasswordChange(change, source, cancellationToken),
                    _ => OnOther(change, source, cancellationToken),
                });
            }
            finally
            {
                _ = source.Close(); // also when it threw: a task still running must hear that its changes are not written
            }
            return source.Close();
        }

        /// <summary>The entry was created. It has all its attributes by now; read them with <see cref="IDirectoryReader"/>.</summary>
        protected virtual Task OnAdd(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>A value of an attribute was added or removed (see <see cref="DirectoryChangeEvent.AttributeChanges"/>).</summary>
        protected virtual Task OnModify(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>The entry was deleted, so change only others (<see cref="SourceChanges.Entry"/>): eDirectory refuses changes to this one.</summary>
        protected virtual Task OnDelete(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>The entry was renamed or moved, from <see cref="DirectoryChangeEvent.PreviousDn"/> to <see cref="DirectoryChangeEvent.Dn"/>.</summary>
        protected virtual Task OnModDn(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>The entry's password was changed. The password itself is never reported.</summary>
        protected virtual Task OnPasswordChange(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>Any other event the filter is configured for (see <see cref="DirectoryChangeEvent.EventType"/>).</summary>
        protected virtual Task OnOther(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}