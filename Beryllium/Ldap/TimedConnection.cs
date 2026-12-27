using Novell.Directory.Ldap;

namespace Beryllium.Ldap
{
    /// <summary>
    /// Limits each operation to the operation timeout: an operation without an answer by then fails as an LDAP
    /// timeout, a connection error, so the pool closes the connection (abandoning the request) and the work can run
    /// on a new one. Whether eDirectory applied it is unknown, which the work handles as for a lost connection.
    /// </summary>
    internal sealed class TimedConnection(IPooledLdapConnection inner, TimeSpan timeout, TimeProvider time) : IPooledLdapConnection
    {
        public IPooledLdapConnection Inner => inner;

        public bool Connected => inner.Connected;

        public Task AddAsync(LdapEntry entry, CancellationToken cancellationToken) =>
            LimitAsync(ct => inner.AddAsync(entry, ct), "add", cancellationToken);

        public Task DeleteAsync(string dn, CancellationToken cancellationToken) =>
            LimitAsync(ct => inner.DeleteAsync(dn, ct), "delete", cancellationToken);

        public Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken) =>
            LimitAsync(ct => inner.ModifyAsync(dn, modifications, ct), "modify", cancellationToken);

        public Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken) =>
            LimitAsync(ct => inner.RenameAsync(dn, newRdn, newParent, deleteOldRdn, ct), "rename", cancellationToken);

        public Task<bool> HasValueAsync(string dn, string attribute, byte[] value, CancellationToken cancellationToken) =>
            LimitAsync(ct => inner.HasValueAsync(dn, attribute, value, ct), "compare", cancellationToken);

        public Task<LdapEntry?> ReadAsync(string dn, string[] attributes, CancellationToken cancellationToken) =>
            LimitAsync(ct => inner.ReadAsync(dn, attributes, ct), "read", cancellationToken);

        public Task PingAsync(CancellationToken cancellationToken) => LimitAsync(inner.PingAsync, "read", cancellationToken);

        /// <summary>Not the pool's connection to close: the pool does that.</summary>
        public void Dispose()
        {
        }

        /// <summary>The pool closes the connection of a request given up on (see <see cref="LdapWait"/>).</summary>
        private Task LimitAsync(Func<CancellationToken, Task> operation, string name, CancellationToken cancellationToken) =>
            LdapWait.LimitAsync(operation, timeout, time, NoAnswer(name), null, cancellationToken);

        /// <inheritdoc cref="LimitAsync"/>
        private Task<T> LimitAsync<T>(Func<CancellationToken, Task<T>> operation, string name, CancellationToken cancellationToken) =>
            LdapWait.LimitAsync<T>(operation, timeout, time, NoAnswer(name), null, cancellationToken);

        private string NoAnswer(string name) => $"No answer to the LDAP {name} within {timeout.TotalSeconds:0} s.";
    }
}