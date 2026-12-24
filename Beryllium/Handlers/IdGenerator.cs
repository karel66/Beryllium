using System.Buffers;
using System.Globalization;

using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Logging;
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

        /// <summary>
        /// Updates tried for one ID before the change is left for later. Each one lost is an ID another caller got, so
        /// only a very busy policy, or one that something else keeps changing, gets there.
        /// </summary>
        internal const int MaxAttempts = 50;

        /// <summary>The longest wait after a lost update; the first are shorter.</summary>
        private static readonly TimeSpan MaxWait = TimeSpan.FromMilliseconds(100);

        /// <summary>A number above every policy's maximum, so that no policy ever has it as its last ID.</summary>
        private const string NeverIssued = "99999999999";

        /// <summary>The server is known to refuse an update that is not first. Set once; two callers checking at once do no harm.</summary>
        private volatile bool _refusesStaleUpdates;

        /// <summary>How it waits after a lost update (tests set it).</summary>
        internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

        public async Task<string> NextIdAsync(string policy, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(policy);
            if (policy.Trim() != policy || policy.AsSpan().ContainsAny(DnCharacters) || policy.Any(char.IsControl))
            {
                throw new ArgumentException($"\"{AttributeChangeText.ForLog(policy)}\" is not a policy name: it begins or ends with a space, or holds a control character or one with a meaning in a DN.", nameof(policy));
            }
            string dn = $"cn={policy},{DN.Trim(options.IdPolicies.ContainerDn)}";

            LostUpdate? lost = null;
            TimeSpan wait = TimeSpan.FromMilliseconds(5);
            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                (string? id, lost) = await TryIssueAsync(policy, dn, lost, cancellationToken);
                if (id is not null)
                {
                    logger.LogDebug("Issued an ID from policy {Policy}", policy);
                    return id;
                }
                logger.LogDebug("Policy {Policy} was changed by another caller; reading it again", policy);
                if (attempt < MaxAttempts)
                {
                    // Without a connection, so callers that compete for one policy do not keep the pool from the others.
                    await this.Delay(Backoff.Jitter(wait, MaxWait, Random.Shared.NextDouble()), cancellationToken);
                    wait = Backoff.Double(wait, MaxWait);
                }
            }
            throw new TransientHandlerException($"No ID from policy {policy} for now: other callers were first {MaxAttempts} times in a row.");
        }

        /// <summary>An update another caller was before: the last ID it was to replace, and the server's answer.</summary>
        private sealed record LostUpdate(string? LastId, LdapException Answer);

        /// <summary>
        /// Tries once to take the next number, on a pooled connection: the ID, or the update that was lost.
        /// <paramref name="lost"/> is the one lost before.
        /// </summary>
        private async Task<(string? Id, LostUpdate? Lost)> TryIssueAsync(string policy, string dn, LostUpdate? lost, CancellationToken cancellationToken)
        {
            (string? Id, LostUpdate? Lost) result = default;
            Exception? failure = null;
            try
            {
                await pool.ExecuteAsync(async (connection, ct) =>
                {
                    // Handed back, not thrown: the pool takes an exception that is not an LDAP answer for a broken connection.
                    try
                    {
                        result = await IssueAsync(connection, policy, dn, lost, ct);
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
            return result;
        }

        /// <summary>
        /// Takes the next number. The pool runs this again on a new connection when the first one broke; whether the update
        /// was applied by then is unknown, so it starts with reading the policy, and at worst skips a number.
        /// </summary>
        private async Task<(string? Id, LostUpdate? Lost)> IssueAsync(IPooledLdapConnection connection, string name, string dn, LostUpdate? lost, CancellationToken ct)
        {
            LdapEntry entry = await connection.ReadAsync(dn, IdPolicy.Attributes, ct)
                ?? throw new IdPolicyException($"There is no ID policy {dn}, or the WriterAccount has no right to see it.");
            IdPolicy policy = IdPolicy.Read(name, entry);
            if (lost is not null && policy.LastId == lost.LastId)
            {
                // Nobody else was first, so trying again would not help. The account may not see the last ID:
                // taken for a new policy, it would start again from the minimum, had the server not refused the add.
                throw new IdPolicyException($"ID policy {dn} has a last ID that cannot be updated; the WriterAccount needs the rights to read " +
                    $"and write {IdPolicy.LastIdAttribute}. {LdapErrors.Describe(lost.Answer)}", lost.Answer);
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
                return (policy.Format(next), null);
            }
            catch (LdapException ex) when (IsConflict(ex))
            {
                return (null, new LostUpdate(policy.LastId, ex));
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
            // Only this answer proves it: another one may be about the value or the schema.
            catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchAttribute)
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