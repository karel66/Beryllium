using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Handlers
{
    /// <summary>
    /// The <see cref="IDirectoryReader"/> handlers get: a base read over the write-back pool, as the WriterAccount, so
    /// it has the pool's TLS, timeouts, reconnect and bind pause. The WriterAccount rather than the monitor account,
    /// which is usually an administrator: handler code acts as the one account it already writes as. Values of
    /// password attributes are taken out of every answer, also when named or under an option (<c>userPassword;binary</c>),
    /// so a handler can never pass one on.
    /// </summary>
    public sealed class DirectoryReader(LdapConnectionPool pool, BerylliumOptions options) : IDirectoryReader
    {
        private readonly HashSet<string> _passwordAttributes = new(options.EffectivePasswordAttributes, StringComparer.OrdinalIgnoreCase);

        public async Task<DirectoryEntry?> ReadEntryAsync(string dn, IEnumerable<string>? attributes = null, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(dn);
            string[] named = attributes is null ? [] : [.. attributes.Where(static a => !string.IsNullOrWhiteSpace(a)).Select(static a => a.Trim())];
            string[] wanted = [.. named.Where(a => !this.IsPassword(a))];
            // Only password attributes named: read none ("1.1"), so the answer still says whether the entry exists.
            string[] request = named.Length == 0 ? ["*"] : wanted.Length == 0 ? ["1.1"] : wanted;

            LdapEntry? entry = null;
            try
            {
                await pool.ExecuteAsync(async (connection, ct) => entry = await connection.ReadAsync(dn, request, ct), cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsTransient(ex))
            {
                throw new TransientHandlerException($"Reading {dn} failed for now: {Describe(ex)}", null, ex);
            }
            catch (LdapException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new DirectoryReadException($"Reading {dn} was refused: {Describe(ex)}", ex.ResultCode, ex);
            }

            if (entry is null)
            {
                return null;
            }
            List<KeyValuePair<string, IReadOnlyList<byte[]>>> read = [];
            foreach (LdapAttribute attribute in entry.GetAttributeSet().Values)
            {
                if (!this.IsPassword(attribute.Name) && attribute.Size() > 0)
                {
                    read.Add(new(attribute.Name, attribute.ByteValueArray));
                }
            }
            return new DirectoryEntry(entry.Dn, read);
        }

        /// <summary>
        /// Errors trying again may fix: the connection's (server down, timeout), a busy server, and a refused bind of the
        /// WriterAccount, which is the service's settings, not the handler's change, so the change waits for it.
        /// </summary>
        private static bool IsTransient(Exception ex) =>
            LdapConnectionPool.IsConnectionError(ex)
            || ex is LdapException { ResultCode: LdapException.Busy or LdapException.Unavailable or LdapException.InvalidCredentials };

        private bool IsPassword(string attribute) => this._passwordAttributes.Contains(attribute.Split(';')[0].Trim());

        private static string Describe(Exception ex) => ex is LdapException ldap
            ? $"{ldap.ResultCode} {ldap.Message}{(string.IsNullOrEmpty(ldap.LdapErrorMessage) ? "" : $" ({ldap.LdapErrorMessage})")}"
            : ex.Message;
    }
}