using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Ldap;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Applies the LDIF records a receiver answered an event with, bound as the filter's account through the
    /// <see cref="LdapConnectionPool"/>. Records are applied in order over one connection; the event's worker waits
    /// meanwhile, so an entry's changes and the writes they cause stay in order.
    /// <list type="bullet">
    /// <item>The server is down or busy (connection lost twice, connect error, no answer in time, busy, unavailable): tried
    /// again from the first record not yet applied, waiting 1 second, then twice as long each time up to
    /// <see cref="RestOptions.MaxRetryDelaySeconds"/>, randomized by ±25 %, for as long as it takes. The event stays
    /// pending meanwhile and is not posted again (unless the service stops first).</item>
    /// <item>A record that was sent but whose answer was lost may already be applied. Tried again, its result counts as
    /// done when it says so: entry already exists for an add, no such object for a delete, value already there or
    /// missing for a modify, and for a rename the old DN gone with the new one present.</item>
    /// <item>A refused bind (wrong or expired password, locked account) is not tried again: the records not yet applied
    /// count as failed and the event is done, and the pool pauses binds as that account
    /// (<see cref="LdapPoolOptions.BindPauseSeconds"/>), so retries cannot lock it.</item>
    /// <item>Any other LDAP error is about the record itself (no rights, no such entry, schema violation): logged with
    /// the record's number, line, DN and change type (never values) and counted as failed, and the records after it are
    /// still applied. A script whose records depend on each other may then fail further on; each failure is logged.
    /// The event is done either way; the receiver hears of failures through its own checks.</item>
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
        /// Applies <paramref name="records"/> as <paramref name="filter"/>'s account. Returns when every record is
        /// applied or failed for good; throws only when stopped.
        /// </summary>
        public async Task ApplyAsync(MonitoredSearch filter, DirectoryChangeEvent change, IReadOnlyList<LdifRecord> records,
            Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken)
        {
            int next = 0, started = -1, failed = 0;
            TimeSpan backoff = TimeSpan.FromSeconds(1);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await pool.ExecuteAsync(filter.ServiceAccountDn!, async (connection, ct) =>
                    {
                        while (next < records.Count)
                        {
                            // Sent before without a known result (the connection broke): it may already be applied.
                            bool again = started == next;
                            started = next;
                            try
                            {
                                await ApplyAsync(connection, records[next], again, ct);
                                metrics?.WriteBackRecords(filter.Name, Name(records[next].ChangeType), "applied");
                            }
                            catch (LdapException ex) when (!IsTransient(ex) && !ct.IsCancellationRequested)
                            {
                                // About this record, not the server: the connection is fine, so go on with the next one.
                                failed++;
                                metrics?.WriteBackRecords(filter.Name, Name(records[next].ChangeType), "failed");
                                logger.LogError("[{Filter}] Write-back for {ChangeType} {Dn} ({DeliveryId}) as {Account}: {Record} failed with {Error}. " +
                                    "Going on with the {Left} record(s) after it.",
                                    filter.Name, change.ChangeType, change.Dn, change.DeliveryId, filter.ServiceAccountDn, records[next], Describe(ex),
                                    records.Count - next - 1);
                            }
                            next++;
                        }
                    }, cancellationToken);

                    logger.Log(failed == 0 ? LogLevel.Information : LogLevel.Warning,
                        "[{Filter}] Wrote back {Applied} of {Count} record(s) for {ChangeType} {Dn} as {Account}{Failed}{Attempt}",
                        filter.Name, records.Count - failed, records.Count, change.ChangeType, change.Dn, filter.ServiceAccountDn,
                        failed == 0 ? "" : $"; {failed} failed", attempt > 1 ? $" on attempt {attempt}" : "");
                    return;
                }
                catch (Exception ex) when (IsTransient(ex) && !cancellationToken.IsCancellationRequested)
                {
                    TimeSpan wait = this.Jittered(backoff);
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, maxDelay.Ticks));
                    logger.Log(attempt == 1 ? LogLevel.Warning : LogLevel.Error,
                        "[{Filter}] Write-back for {ChangeType} {Dn} as {Account} failed at {Record} (attempt {Attempt}): {Error}. " +
                        "{Done} of {Count} record(s) done; trying again from there in {Wait}.",
                        filter.Name, change.ChangeType, change.Dn, filter.ServiceAccountDn, records[next], attempt, Describe(ex),
                        next, records.Count, wait);
                    await delay(wait, cancellationToken);
                }
                catch (LdapException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Only a connect or bind gets here (record errors are handled above): nothing more can be written now.
                    for (int i = next; i < records.Count; i++)
                    {
                        metrics?.WriteBackRecords(filter.Name, Name(records[i].ChangeType), "failed");
                    }
                    logger.LogError("[{Filter}] Write-back for {ChangeType} {Dn} ({DeliveryId}) as {Account} cannot bind: {Error}. " +
                        "{Done} of {Count} record(s) applied; the other {Left} are not, and are not tried again.",
                        filter.Name, change.ChangeType, change.Dn, change.DeliveryId, filter.ServiceAccountDn, Describe(ex),
                        next - failed, records.Count, records.Count - next);
                    return;
                }
            }
        }

        /// <summary>Applies one record; <paramref name="again"/> accepts the results that show it was applied before.</summary>
        internal static async Task ApplyAsync(IPooledLdapConnection connection, LdifRecord record, bool again, CancellationToken ct)
        {
            try
            {
                switch (record.ChangeType)
                {
                    case LdifChangeType.Add:
                        LdapAttributeSet attributes = [];
                        foreach (LdifAttribute attribute in record.Attributes)
                        {
                            attributes.Add(ToLdap(attribute.Name, attribute.Values));
                        }
                        await connection.AddAsync(new LdapEntry(record.Dn, attributes), ct);
                        break;
                    case LdifChangeType.Delete:
                        await connection.DeleteAsync(record.Dn, ct);
                        break;
                    case LdifChangeType.Modify:
                        LdapModification[] modifications = [.. record.Modifications.Select(static m => new LdapModification(m.Kind switch
                        {
                            LdifModificationKind.Add => LdapModification.Add,
                            LdifModificationKind.Delete => LdapModification.Delete,
                            _ => LdapModification.Replace,
                        }, ToLdap(m.Attribute, m.Values)))];
                        await connection.ModifyAsync(record.Dn, modifications, ct);
                        break;
                    case LdifChangeType.ModRdn:
                        await connection.RenameAsync(record.Dn, record.NewRdn!, record.NewSuperior, record.DeleteOldRdn, ct);
                        break;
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

        private static async Task<bool> AlreadyAppliedAsync(IPooledLdapConnection connection, LdifRecord record, LdapException ex, CancellationToken ct) =>
            (record.ChangeType, ex.ResultCode) switch
            {
                (LdifChangeType.Add, LdapException.EntryAlreadyExists) => true,
                (LdifChangeType.Delete, LdapException.NoSuchObject) => true,
                (LdifChangeType.Modify, LdapException.AttributeOrValueExists or LdapException.NoSuchAttribute) => true,
                (LdifChangeType.ModRdn, LdapException.NoSuchObject or LdapException.EntryAlreadyExists) =>
                    !await connection.ExistsAsync(record.Dn, ct) && await connection.ExistsAsync(record.NewDn!, ct),
                _ => false,
            };

        private static LdapAttribute ToLdap(string name, IReadOnlyList<byte[]> values)
        {
            LdapAttribute attribute = new(name);
            foreach (byte[] value in values)
            {
                attribute.AddValue(value);
            }
            return attribute;
        }

        private TimeSpan Jittered(TimeSpan delay)
        {
            TimeSpan wait = TimeSpan.FromTicks((long)(delay.Ticks * (0.75 + (0.5 * Math.Clamp(this.Random(), 0, 1)))));
            return wait < maxDelay ? wait : maxDelay;
        }

        internal static string Name(LdifChangeType type) => type.ToString().ToLowerInvariant();

        // The result code and the server's message: eDirectory's messages name the error, not the values.
        private static string Describe(Exception ex) => ex is LdapException ldap
            ? $"{ldap.ResultCode} {ldap.Message}{(string.IsNullOrEmpty(ldap.LdapErrorMessage) ? "" : $" ({ldap.LdapErrorMessage})")}"
            : ex.Message;
    }
}