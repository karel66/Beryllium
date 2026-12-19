using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Ldap;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Applies the records a handler returned for an event, bound as the writer account through the
    /// <see cref="LdapConnectionPool"/>. Records are applied in order over one connection; the event's worker waits
    /// meanwhile, so an entry's changes and the writes they cause stay in order.
    /// <list type="bullet">
    /// <item>The server is down or busy (connection lost twice, connect error, no answer in time, busy, unavailable): tried
    /// again from the first record not yet applied, waiting 1 second, then twice as long each time up to
    /// <see cref="HandlersOptions.MaxRetryDelaySeconds"/>, randomized by ±25 %, for as long as it takes. The event stays
    /// pending meanwhile and is not handed to the handler again (unless the service stops first).</item>
    /// <item>A record that was sent but whose answer was lost may already be applied, and so may any record of an event
    /// handed over again after a stop (<see cref="DirectoryChangeEvent.Replayed"/>). Tried again, its result counts as
    /// done when it says so: entry already exists for an add, no such object for a delete, for a modify a value already
    /// there or missing with every modification found to hold, and for a rename the old DN gone with the new one present.</item>
    /// <item>A refused bind (wrong or expired password, locked account) is not tried again: the records not yet applied
    /// count as failed and the event is done, and the pool pauses binds as that account
    /// (<see cref="LdapPoolOptions.BindPauseSeconds"/>), so retries cannot lock it.</item>
    /// <item>Any other LDAP error is about the record itself (no rights, no such entry, schema violation): logged with
    /// the record's number, DN and change type (never values) and counted as failed, and the records after it are
    /// still applied. A response whose records depend on each other may then fail further on; each failure is logged.
    /// The event is done either way; the handler hears of failures through its own checks.</item>
    /// </list>
    /// </summary>
    public sealed class WriteBack(LdapConnectionPool pool, ILogger logger, BerylliumMetrics? metrics, TimeSpan maxDelay)
    {
        /// <summary>
        /// LDAP errors worth trying again: about the server or the connection, not the record. A refused bind is not one:
        /// trying it again and again could lock the account.
        /// </summary>
        internal static bool IsTransient(Exception ex) =>
            LdapConnectionPool.IsConnectionError(ex)
            || ex is LdapException { ResultCode: LdapException.Busy or LdapException.Unavailable };

        /// <summary>Randomness of the waits (tests set it).</summary>
        internal Func<double> Random { get; set; } = System.Random.Shared.NextDouble;

        /// <summary>
        /// Applies <paramref name="records"/> for <paramref name="filter"/>, as the writer account. Returns when every record is
        /// applied or failed for good; throws only when stopped.
        /// </summary>
        public async Task ApplyAsync(MonitoredSearch filter, DirectoryChangeEvent change, IReadOnlyList<ChangeRecord> records,
            Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken)
        {
            int next = 0, started = -1, failed = 0;
            TimeSpan backoff = Backoff.First;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await pool.ExecuteAsync(async (connection, ct) =>
                    {
                        while (next < records.Count)
                        {
                            // Sent before without a known result (the connection broke), or the event is handed over again
                            // after a stop, which may have come in the middle of its write-back: it may already be applied.
                            bool again = started == next || change.Replayed;
                            started = next;
                            try
                            {
                                await ApplyAsync(connection, records[next], again, ct);
                                metrics?.WriteBackRecords(filter.Name, records[next].ChangeType, "applied");
                            }
                            catch (LdapException ex) when (!IsTransient(ex) && !ct.IsCancellationRequested)
                            {
                                // About this record, not the server: the connection is fine, so go on with the next one.
                                failed++;
                                metrics?.WriteBackRecords(filter.Name, records[next].ChangeType, "failed");
                                logger.LogError("[{Filter}] Write-back for {ChangeType} {Dn} ({DeliveryId}) as {Account}: {Record} failed with {Error}. " +
                                    "Going on with the {Left} record(s) after it.",
                                    filter.Name, change.ChangeType, change.Dn, change.DeliveryId, pool.AccountDn, Describe(next + 1, records[next]), Describe(ex),
                                    records.Count - next - 1);
                            }
                            next++;
                        }
                    }, cancellationToken);

                    logger.Log(failed == 0 ? LogLevel.Information : LogLevel.Warning,
                        "[{Filter}] Wrote back {Applied} of {Count} record(s) for {ChangeType} {Dn} as {Account}{Failed}{Attempt}",
                        filter.Name, records.Count - failed, records.Count, change.ChangeType, change.Dn, pool.AccountDn,
                        failed == 0 ? "" : $"; {failed} failed", attempt > 1 ? $" on attempt {attempt}" : "");
                    return;
                }
                catch (Exception ex) when (IsTransient(ex) && !cancellationToken.IsCancellationRequested)
                {
                    TimeSpan wait = Backoff.Jitter(backoff, maxDelay, this.Random());
                    backoff = Backoff.Double(backoff, maxDelay);
                    logger.Log(attempt == 1 ? LogLevel.Warning : LogLevel.Error,
                        "[{Filter}] Write-back for {ChangeType} {Dn} as {Account} failed at {Record} (attempt {Attempt}): {Error}. " +
                        "{Done} of {Count} record(s) done; trying again from there in {Wait}.",
                        filter.Name, change.ChangeType, change.Dn, pool.AccountDn, Describe(next + 1, records[next]), attempt, Describe(ex),
                        next, records.Count, wait);
                    await delay(wait, cancellationToken);
                }
                catch (LdapException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Only a connect or bind gets here (record errors are handled above): nothing more can be written now.
                    for (int i = next; i < records.Count; i++)
                    {
                        metrics?.WriteBackRecords(filter.Name, records[i].ChangeType, "failed");
                    }
                    logger.LogError("[{Filter}] Write-back for {ChangeType} {Dn} ({DeliveryId}) as {Account} cannot bind: {Error}. " +
                        "{Done} of {Count} record(s) applied; the other {Left} are not, and are not tried again.",
                        filter.Name, change.ChangeType, change.Dn, change.DeliveryId, pool.AccountDn, Describe(ex),
                        next - failed, records.Count, records.Count - next);
                    return;
                }
            }
        }

        /// <summary>Applies one record; <paramref name="again"/> accepts the results that show it was applied before.</summary>
        internal static async Task ApplyAsync(IPooledLdapConnection connection, ChangeRecord record, bool again, CancellationToken ct)
        {
            try
            {
                switch (record)
                {
                    case AddEntry add:
                        LdapAttributeSet attributes = [];
                        foreach (EntryAttribute attribute in add.Attributes)
                        {
                            // An add carries each attribute once, and LdapAttributeSet.Add ignores a name it already has,
                            // so a name given twice (in any case) adds its values to the first, as repeated lines do in LDIF.
                            if (attributes.TryGetValue(attribute.Name, out LdapAttribute? first))
                            {
                                foreach (byte[] value in attribute.Values)
                                {
                                    first.AddValue(value);
                                }
                            }
                            else
                            {
                                attributes.Add(ToLdap(attribute.Name, attribute.Values));
                            }
                        }
                        await connection.AddAsync(new LdapEntry(add.Dn, attributes), ct);
                        break;
                    case DeleteEntry delete:
                        await connection.DeleteAsync(delete.Dn, ct);
                        break;
                    case ModifyEntry modify:
                        LdapModification[] modifications = [.. modify.Modifications.Select(static m => new LdapModification(m.Kind switch
                        {
                            ModificationKind.Add => LdapModification.Add,
                            ModificationKind.Delete => LdapModification.Delete,
                            _ => LdapModification.Replace,
                        }, ToLdap(m.Attribute, m.Values)))];
                        await connection.ModifyAsync(modify.Dn, modifications, ct);
                        break;
                    case RenameEntry rename:
                        await connection.RenameAsync(rename.Dn, rename.NewRdn, rename.NewSuperior, rename.DeleteOldRdn, ct);
                        break;
                    default:
                        // ChangeRecord can only be derived in Beryllium.API, so this is a bug, not a handler's mistake.
                        throw new InvalidOperationException($"Unknown change record type {record.GetType().Name}.");
                }
            }
            catch (LdapException ex) when (again && !LdapConnectionPool.IsConnectionError(ex))
            {
                if (!await AlreadyAppliedAsync(connection, record, ex, ct))
                {
                    throw;
                }
            }
        }

        private static async Task<bool> AlreadyAppliedAsync(IPooledLdapConnection connection, ChangeRecord record, LdapException ex, CancellationToken ct)
        {
            try
            {
                return (record, ex.ResultCode) switch
                {
                    (AddEntry, LdapException.EntryAlreadyExists) => true,
                    (DeleteEntry, LdapException.NoSuchObject) => true,
                    (ModifyEntry modify, LdapException.AttributeOrValueExists or LdapException.NoSuchAttribute) => await HoldsAsync(connection, modify, ct),
                    (RenameEntry rename, LdapException.NoSuchObject or LdapException.EntryAlreadyExists) =>
                        !await connection.ExistsAsync(rename.Dn, ct) && await connection.ExistsAsync(NewDn(rename), ct),
                    _ => false,
                };
            }
            catch (LdapException check) when (!LdapConnectionPool.IsConnectionError(check))
            {
                // The entry cannot be read as needed: the record's own error stands.
                return false;
            }
        }

        /// <summary>
        /// Whether every modification of <paramref name="modify"/> holds on the entry now: values added are there, values
        /// deleted are not (a whole attribute deleted has no values), and a replaced attribute has exactly the new values.
        /// A modify is all or nothing, so one conflicting modification ("value exists", "no such attribute") does not show
        /// that the first try was applied: it may never have arrived, and then none of it was. Values are compared by the
        /// server (LDAP compare), with the attribute's matching rule. Modifications of one attribute that undo each other
        /// cannot all hold, and the record's error stands.
        /// </summary>
        private static async Task<bool> HoldsAsync(IPooledLdapConnection connection, ModifyEntry modify, CancellationToken ct)
        {
            foreach (AttributeModification m in modify.Modifications)
            {
                bool holds = m.Kind switch
                {
                    ModificationKind.Add => await HasAllAsync(connection, modify.Dn, m, ct),
                    ModificationKind.Delete when m.Values.Count == 0 => await connection.CountValuesAsync(modify.Dn, m.Attribute, ct) == 0,
                    ModificationKind.Delete => !await HasAnyAsync(connection, modify.Dn, m, ct),
                    _ => await connection.CountValuesAsync(modify.Dn, m.Attribute, ct) == m.Values.Count && await HasAllAsync(connection, modify.Dn, m, ct),
                };
                if (!holds)
                {
                    return false;
                }
            }
            return true;
        }

        private static async Task<bool> HasAllAsync(IPooledLdapConnection connection, string dn, AttributeModification m, CancellationToken ct)
        {
            foreach (byte[] value in m.Values)
            {
                if (!await connection.HasValueAsync(dn, m.Attribute, value, ct))
                {
                    return false;
                }
            }
            return true;
        }

        private static async Task<bool> HasAnyAsync(IPooledLdapConnection connection, string dn, AttributeModification m, CancellationToken ct)
        {
            foreach (byte[] value in m.Values)
            {
                if (await connection.HasValueAsync(dn, m.Attribute, value, ct))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The DN of the entry after the rename: the new RDN under the new superior, or under the old parent. An entry
        /// without a parent gets the RDN alone.
        /// </summary>
        internal static string NewDn(RenameEntry rename) =>
            (rename.NewSuperior ?? DN.Parent(rename.Dn)) is { Length: > 0 } parent ? $"{rename.NewRdn},{parent}" : rename.NewRdn;

        private static LdapAttribute ToLdap(string name, IReadOnlyList<byte[]> values)
        {
            LdapAttribute attribute = new(name);
            foreach (byte[] value in values)
            {
                attribute.AddValue(value);
            }
            return attribute;
        }

        /// <summary>Names a record for the log by its number, DN and change type. Never <c>{record}</c>: its text is LDIF with the values.</summary>
        internal static string Describe(int number, ChangeRecord record) => $"record {number} ({record.Dn}, {record.ChangeType})";

        // The result code and the server's message: eDirectory's messages name the error, not the values.
        private static string Describe(Exception ex) => ex is LdapException ldap
            ? $"{ldap.ResultCode} {ldap.Message}{(string.IsNullOrEmpty(ldap.LdapErrorMessage) ? "" : $" ({ldap.LdapErrorMessage})")}"
            : ex.Message;
    }
}