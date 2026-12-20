namespace Beryllium.API
{
    /// <summary>
    /// Reads entries from eDirectory for a handler. An eDirectory event carries only the attribute that changed, so a
    /// handler that needs other attributes of the entry (its GUID, uid, mail, a group's members) reads them here
    /// rather than bringing its own LDAP library, TLS setup and credentials. A handler gets one by taking it in its
    /// constructor; the service then requires <c>Beryllium:WriterAccount</c> with a password, the account it reads as.
    /// <para>
    /// Reads go over the service's write-back connections (<c>Beryllium:Pool</c>): TLS, the operation timeout and the
    /// pause after a refused bind apply to them, and they share those connections with write-back.
    /// </para>
    /// <para>
    /// A read shows the entry as it is when the handler runs, not as it was when the change happened: after a backlog,
    /// or a change handed over again after a restart, the entry may have changed since, or be gone (null). When a
    /// <c>CreateEntry</c> change is handled, the entry already has every attribute it was created with (verified on
    /// eDirectory 9), so a handler can read it then rather than collect the <c>AddValue</c> changes that follow.
    /// </para>
    /// </summary>
    public interface IDirectoryReader
    {
        /// <summary>
        /// Reads the entry <paramref name="dn"/>, or returns null when there is no such entry.
        /// <paramref name="attributes"/> names the attributes to read; null or none reads all the user attributes the
        /// account may see (<c>*</c>). Operational attributes (<c>GUID</c>, <c>modifyTimestamp</c>, ...) come only
        /// when named. Values of password attributes (<c>Beryllium:PasswordAttributes</c>) are never returned, even
        /// when named.
        /// </summary>
        /// <exception cref="TransientHandlerException">
        /// The server could not be reached, was busy or did not answer in time, or the WriterAccount's bind was refused.
        /// Let it go: Beryllium tries the change again later, as for the handler's own transient errors.
        /// </exception>
        /// <exception cref="DirectoryReadException">The server refused the read for another reason (no rights, a bad DN).</exception>
        Task<DirectoryEntry?> ReadEntryAsync(string dn, IEnumerable<string>? attributes = null, CancellationToken cancellationToken = default);
    }
}