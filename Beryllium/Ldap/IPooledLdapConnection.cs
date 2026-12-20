using Novell.Directory.Ldap;

namespace Beryllium.Ldap
{
    /// <summary>The LDAP operations write-back needs, on one bound connection (an interface so tests can fake it).</summary>
    public interface IPooledLdapConnection : IDisposable
    {
        bool Connected { get; }

        Task AddAsync(LdapEntry entry, CancellationToken cancellationToken);

        Task DeleteAsync(string dn, CancellationToken cancellationToken);

        Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken);

        /// <summary>Renames <paramref name="dn"/>, and moves it under <paramref name="newParent"/> when that is not null.</summary>
        Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken);

        /// <summary>Whether the entry exists (a base read of no attributes).</summary>
        Task<bool> ExistsAsync(string dn, CancellationToken cancellationToken);

        /// <summary>
        /// Whether the attribute of the entry has the value, by an LDAP compare, so the server's matching rule decides (a
        /// name in another case is the same value for most attributes). False when the entry has no such attribute.
        /// </summary>
        Task<bool> HasValueAsync(string dn, string attribute, byte[] value, CancellationToken cancellationToken);

        /// <summary>How many values the attribute of the entry has; 0 when it has none.</summary>
        Task<int> CountValuesAsync(string dn, string attribute, CancellationToken cancellationToken);

        /// <summary>A base read of the entry's <paramref name="attributes"/> (for handlers); null when there is no such entry.</summary>
        Task<LdapEntry?> ReadAsync(string dn, string[] attributes, CancellationToken cancellationToken);

        /// <summary>Reads the root DSE, to see that an idle connection still works.</summary>
        Task PingAsync(CancellationToken cancellationToken);
    }
}