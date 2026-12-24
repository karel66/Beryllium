namespace Beryllium.API
{
    /// <summary>
    /// Issues unique IDs (a workforce ID, a uid number) for a handler to write to entries. The numbers come from ID
    /// policies, objects in eDirectory with the attributes of NetIQ's ID Provider driver: a range, a prefix, and the last ID
    /// issued. A handler gets the generator by taking it in its constructor; the service then requires
    /// <c>Beryllium:IdPolicies:ContainerDn</c>, where the policies are, and <c>Beryllium:WriterAccount</c> with a
    /// password, the account that reads and updates them.
    /// <para>
    /// No ID is issued twice, but some are skipped: an ID is taken when it is issued, also when the handler then fails
    /// or its record is refused. A change handed over again (after a <see cref="TransientHandlerException"/> or a
    /// restart) would get another ID, so read first whether the entry has one (<see cref="IDirectoryReader"/>), and ask
    /// for an ID last, when nothing else can fail.
    /// </para>
    /// </summary>
    public interface IIdGenerator
    {
        /// <summary>
        /// The next ID of the policy named <paramref name="policy"/> (its <c>cn</c>, such as <c>wfid</c>), with the
        /// policy's prefix and leading zeros: <c>WFID10000042</c>. It is recorded in the policy before it is returned.
        /// </summary>
        /// <exception cref="TransientHandlerException">
        /// The server could not be reached, was busy or did not answer in time, the WriterAccount's bind was refused,
        /// the policy's range is used up, or the server has an option on with which IDs could be issued twice. Let it go:
        /// Beryllium tries the change again later, by when an administrator may have raised the maximum or turned it off.
        /// </exception>
        /// <exception cref="IdPolicyException">There is no such policy, the account has no rights to it, or its values cannot be used.</exception>
        /// <exception cref="ArgumentException">
        /// <paramref name="policy"/> is blank, begins or ends with a space, or holds a character with a meaning in a DN.
        /// </exception>
        Task<string> NextIdAsync(string policy, CancellationToken cancellationToken = default);
    }
}