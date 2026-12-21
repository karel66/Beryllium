using Novell.Directory.Ldap;

namespace Beryllium.Ldap
{
    /// <summary>
    /// A Novell connection as the pool uses it. Every request carries a client time limit (the operation timeout), so
    /// a thread waiting in Novell for an answer that never comes is released even when nobody closes the connection;
    /// <see cref="TimedConnection"/> has already given up on it by then.
    /// </summary>
    internal sealed class NovellConnection(LdapConnection connection, TimeSpan timeLimit) : IPooledLdapConnection
    {
        private readonly LdapConstraints _constraints = new() { TimeLimit = Milliseconds(timeLimit), ReferralFollowing = false };
        private readonly LdapSearchConstraints _search = new() { TimeLimit = Milliseconds(timeLimit), ReferralFollowing = false };

        public bool Connected => connection.Connected;

        public Task AddAsync(LdapEntry entry, CancellationToken cancellationToken) => connection.AddAsync(entry, this._constraints, cancellationToken);

        public Task DeleteAsync(string dn, CancellationToken cancellationToken) => connection.DeleteAsync(dn, this._constraints, cancellationToken);

        public Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken) =>
            connection.ModifyAsync(dn, modifications, this._constraints, cancellationToken);

        public Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken) =>
            newParent is null
                ? connection.RenameAsync(dn, newRdn, deleteOldRdn, this._constraints, cancellationToken)
                : connection.RenameAsync(dn, newRdn, newParent, deleteOldRdn, this._constraints, cancellationToken);

        public async Task<bool> HasValueAsync(string dn, string attribute, byte[] value, CancellationToken cancellationToken)
        {
            try
            {
                return await connection.CompareAsync(dn, new LdapAttribute(attribute, value), this._constraints, cancellationToken);
            }
            catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchAttribute)
            {
                return false;
            }
        }

        public async Task<LdapEntry?> ReadAsync(string dn, string[] attributes, CancellationToken cancellationToken)
        {
            try
            {
                return await connection.ReadAsync(dn, attributes, this._search, cancellationToken);
            }
            catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchObject)
            {
                return null;
            }
        }

        public Task PingAsync(CancellationToken cancellationToken) => connection.ReadAsync("", ["vendorVersion"], this._search, cancellationToken);

        public void Dispose() => connection.Dispose();

        private static int Milliseconds(TimeSpan limit) => (int)Math.Min(int.MaxValue, limit.TotalMilliseconds);
    }
}