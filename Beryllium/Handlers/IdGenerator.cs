using System.Buffers;
using System.Globalization;

using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Handlers
{
    /// <summary>
    /// The <see cref="IIdGenerator"/> handlers get. It reads the policy and records the next number in it, over the
    /// write-back pool, as the WriterAccount.
    /// <para>
    /// What keeps IDs unique is the update: one modify that deletes the last ID that was read and adds the new one.
    /// eDirectory applies it whole or not at all, so when another caller (a worker, or a second service) was first, the
    /// value to delete is gone, the modify fails, and the policy is read again. A replace would succeed for both. For
    /// the first ID there is nothing to delete, and the add fails when there is a value, as the attribute takes one.
    /// There is no lock in the service: it would add nothing, and would let one filter hold up another.
    /// </para>
    /// <para>
    /// A server with the option <c>ldapPermissiveModify</c> on does not refuse such an update: it takes deleting a value that
    /// is gone, and adding one that is there, for done, so two callers would get the same number. The generator checks
    /// that once, with an update that must be refused, and issues nothing on such a server.
    /// </para>
    /// <para>
    /// This holds on one server. Replicas synchronise with a delay, so <c>Beryllium:Host</c> must name one server, not a
    /// load balancer or an alias of several, and be the same for all services that issue from a policy.
    /// </para>
    /// </summary>
    public sealed class IdGenerator(LdapConnectionPool pool, BerylliumOptions options, ILogger<IdGenerator> logger) : IIdGenerator
    {
        /// <summary>Characters with a meaning in a DN: with one, a name from data could point at an entry elsewhere.</summary>
        private static readonly SearchValues<char> DnCharacters = SearchValues.Create(",+\"\\<>;=#\0");

        /// <summary>A number above every policy's maximum, so that no policy ever has it as its last ID.</summary>
        private const string NeverIssued = "99999999999";

        /// <summary>The server is known to refuse an update that is not first. Set once; two callers checking at once do no harm.</summary>
        private volatile bool _refusesStaleUpdates;

        public async Task<string> NextIdAsync(string policy, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(policy);
            if (policy.Trim() != policy || policy.AsSpan().ContainsAny(DnCharacters))
            {
                throw new ArgumentException($"\"{policy}\" is not a policy name: it begins or ends with a space, or holds a character with a meaning in a DN.", nameof(policy));
            }
            string dn = $"cn={policy},{options.IdPolicies.ContainerDn}";

            string? id = null;
            Exception? failure = null;
            try
            {
                await pool.ExecuteAsync(async (connection, ct) =>
                {
                    // Handed back, not thrown: the pool takes an exception that is not an LDAP answer for a broken connection.
                    try
                    {
                        id = await IssueAsync(connection, policy, dn, ct);
                    }
                    catch (Exception ex) when (ex is IdPolicyException or TransientHandlerException)
                    {
                        failure = ex;
                    }
                }, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && LdapErrors.IsTransientForHandlers(ex))
            {
                throw new TransientHandlerException($"No ID from policy {policy} for now: {LdapErrors.Describe(ex)}", null, ex);
            }
            catch (LdapException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IdPolicyException($"No ID from policy {dn}: {LdapErrors.Describe(ex)}", ex);
            }

            if (failure is not null)
            {
                throw failure;
            }
            logger.LogDebug("Issued an ID from policy {Policy}", policy);
            return id!;
        }

        /// <summary>
        /// Takes the next number. The pool runs this again on a new connection when the first one broke; whether the update
        /// was applied by then is unknown, so it starts with reading the policy, and at worst skips a number.
        /// </summary>
        private async Task<string> IssueAsync(IPooledLdapConnection connection, string name, string dn, CancellationToken ct)
        {
            LdapException? conflict = null;
            string? lastSeen = null;
            while (true)
            {
                LdapEntry entry = await connection.ReadAsync(dn, IdPolicy.Attributes, ct)
                    ?? throw new IdPolicyException($"There is no ID policy {dn}, or the WriterAccount has no right to see it.");
                IdPolicy policy = IdPolicy.Read(name, entry);
                if (conflict is not null && policy.LastId == lastSeen)
                {
                    // Nobody else was first, so trying again would go on for ever. The account may not see the last ID:
                    // taken for a new policy, it would start again from the minimum, had the server not refused the add.
                    throw new IdPolicyException($"ID policy {dn} has a last ID that cannot be updated; the WriterAccount needs the rights to read " +
                        $"and write {IdPolicy.LastIdAttribute}. {LdapErrors.Describe(conflict)}", conflict);
                }
                long next = policy.Next()
                    ?? throw new TransientHandlerException($"ID policy {name} has no IDs left; raise its {IdPolicy.MaxAttribute}.");

                if (!this._refusesStaleUpdates)
                {
                    await CheckStaleUpdatesAreRefusedAsync(connection, dn, ct);
                }

                LdapModification add = new(LdapModification.Add, new LdapAttribute(IdPolicy.LastIdAttribute, next.ToString(CultureInfo.InvariantCulture)));
                LdapModification[] update = policy.LastId is null
                    ? [add]
                    : [new LdapModification(LdapModification.Delete, new LdapAttribute(IdPolicy.LastIdAttribute, policy.LastId)), add];
                try
                {
                    await connection.ModifyAsync(dn, update, ct);
                    return policy.Format(next);
                }
                catch (LdapException ex) when (IsConflict(ex))
                {
                    logger.LogDebug("Policy {Policy} was changed by another caller; reading it again", name);
                    conflict = ex;
                    lastSeen = policy.LastId;
                }
            }
        }

        /// <summary>
        /// Deletes a last ID the policy cannot have, which changes nothing. When the server takes that for done, no ID can
        /// be issued safely; the change waits, as it is the server's setting that has to change.
        /// </summary>
        private async Task CheckStaleUpdatesAreRefusedAsync(IPooledLdapConnection connection, string dn, CancellationToken ct)
        {
            try
            {
                await connection.ModifyAsync(dn, [new LdapModification(LdapModification.Delete, new LdapAttribute(IdPolicy.LastIdAttribute, NeverIssued))], ct);
            }
            catch (LdapException ex) when (IsConflict(ex))
            {
                this._refusesStaleUpdates = true;
                return;
            }
            throw new TransientHandlerException("No IDs are issued: the LDAP server takes deleting a value that is not there for done, so two callers " +
                "could get the same ID. Turn off ldapPermissiveModify on its LDAP Server object.");
        }

        /// <summary>The value to delete is gone, or there is one already: another caller was first.</summary>
        private static bool IsConflict(LdapException ex) =>
            ex.ResultCode is LdapException.NoSuchAttribute or LdapException.AttributeOrValueExists or LdapException.ConstraintViolation;
    }
}