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
    /// pending meanwhile and is not handed to the handler again.</item>
    /// <item>Each time a record is done (applied, or failed for good) the caller hears how many are, so a restart goes on
    /// from the first record not done (see <see cref="IWriteBackCheckpoint"/>): during a wait for the server, and also
    /// when the service stops while a record is under way. Otherwise the records done before it would be applied again,
    /// and one that depends on a later one would fail (a modify of an entry renamed since) or do it twice (an add of an
    /// entry then renamed).</item>
    /// <item>A record that was sent but whose answer was lost may already be applied, and so may any record of an event
    /// read back after a stop (<see cref="DirectoryChangeEvent.Replayed"/>), whether its write-back resumes or its handler
    /// is called again. Tried again, its result counts as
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
        /// <param name="start">The first record to apply: those before it were done before a restart.</param>
        /// <param name="progress">
        /// Called each time a record is done (applied, or failed for good) and others are left, with the number done. Not
        /// after the last one: the event is then finished.
        /// </param>
        public async Task ApplyAsync(FilterOptions filter, DirectoryChangeEvent change, IReadOnlyList<ChangeRecord> records,
            Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken, int start = 0, Action<int>? progress = null)
        {
            int recordIndex = start; // the first record not done yet, so also how many are done
            int lastAttemptedIndex = -1, failedCount = 0;
            TimeSpan backoff = Backoff.First;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await pool.ExecuteAsync(async (connection, ct) =>
                    {
                        while (recordIndex < records.Count)
                        {
                            // Sent before without a known result (the connection broke), or the event is handed over again
                            // after a stop, which may have come in the middle of its write-back: it may already be applied.
                            bool mayAlreadyBeApplied = lastAttemptedIndex == recordIndex || change.Replayed;
                            lastAttemptedIndex = recordIndex;
                            try
                            {
                                await ApplyAsync(connection, records[recordIndex], mayAlreadyBeApplied, ct);
                                metrics?.WriteBackRecords(filter.Name, records[recordIndex].ChangeType, "applied");
                            }
                            catch (LdapException ex) when (!IsTransient(ex) && !ct.IsCancellationRequested)
                            {
                                // About this record, not the server: the connection is fine, so go on with the next one.
                                failedCount++;
                                metrics?.WriteBackRecords(filter.Name, records[recordIndex].ChangeType, "failed");
                                logger.LogError("[{Filter}] Write-back for {ChangeType} {Dn} ({DeliveryId}) as {Account}: {Record} failed with {Error}. " +
                                    "Going on with the {Left} record(s) after it.",
                                    filter.Name, change.ChangeType, change.Dn, change.DeliveryId, pool.AccountDn, Describe(recordIndex + 1, records[recordIndex]), Describe(ex),
                                    records.Count - recordIndex - 1);
                            }
                            recordIndex++;
                            if (recordIndex < records.Count)
                            {
                                progress?.Invoke(recordIndex);
                            }
                        }
                    }, cancellationToken);

                    logger.Log(failedCount == 0 ? LogLevel.Information : LogLevel.Warning,
                        "[{Filter}] Wrote back {Applied} of {Count} record(s) for {ChangeType} {Dn} as {Account}{Failed}{Attempt}{Resumed}",
                        filter.Name, records.Count - start - failedCount, records.Count - start, change.ChangeType, change.Dn, pool.AccountDn,
                        failedCount == 0 ? "" : $"; {failedCount} failed", attempt > 1 ? $" on attempt {attempt}" : "",
                        start > 0 ? $" (the {start} before them were done before a restart)" : "");
                    return;
                }
                catch (Exception ex) when (IsTransient(ex) && !cancellationToken.IsCancellationRequested)
                {
                    TimeSpan wait = Backoff.Jitter(backoff, maxDelay, this.Random());
                    backoff = Backoff.Double(backoff, maxDelay);
                    logger.Log(attempt == 1 ? LogLevel.Warning : LogLevel.Error,
                        "[{Filter}] Write-back for {ChangeType} {Dn} as {Account} failed at {Record} (attempt {Attempt}): {Error}. " +
                        "{Done} of {Count} record(s) done; trying again from there in {Wait}.",
                        filter.Name, change.ChangeType, change.Dn, pool.AccountDn, Describe(recordIndex + 1, records[recordIndex]), attempt, Describe(ex),
                        recordIndex, records.Count, wait);
                    await delay(wait, cancellationToken);
                }
                catch (LdapException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Only a connect or bind gets here (record errors are handled above): nothing more can be written now.
                    for (int i = recordIndex; i < records.Count; i++)
                    {
                        metrics?.WriteBackRecords(filter.Name, records[i].ChangeType, "failed");
                    }
                    logger.LogError("[{Filter}] Write-back for {ChangeType} {Dn} ({DeliveryId}) as {Account} cannot bind: {Error}. " +
                        "{Applied} of {Count} record(s) applied; the other {Left} are not, and are not tried again.",
                        filter.Name, change.ChangeType, change.Dn, change.DeliveryId, pool.AccountDn, Describe(ex),
                        recordIndex - start - failedCount, records.Count - start, records.Count - recordIndex);
                    return;
                }
            }
        }

        /// <summary>Applies one record; <paramref name="mayAlreadyBeApplied"/> accepts the results that show it was applied before.</summary>
        internal static async Task ApplyAsync(IPooledLdapConnection connection, ChangeRecord record, bool mayAlreadyBeApplied, CancellationToken ct)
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
                                _ = attributes.Add(ToLdap(attribute.Name, attribute.Values));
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
            catch (LdapException ex) when (mayAlreadyBeApplied && !LdapConnectionPool.IsConnectionError(ex))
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
                        await connection.ReadAsync(rename.Dn, NoAttributes, ct) is null
                        && await connection.ReadAsync(NewDn(rename), NoAttributes, ct) is not null,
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
        /// Whether the entry is now as <paramref name="modify"/> leaves it. A modify is all or nothing, so one conflicting
        /// modification ("value exists", "no such attribute") does not show that the first try was applied: it may never
        /// have arrived, and then none of it was. An attribute's modifications are followed in order, as the server
        /// applies them, because later ones build on earlier ones (a replace, then an add): after a replace or a whole
        /// delete, the attribute must have exactly the values that leaves; before one, the values last added must be there
        /// and the values last deleted must not. Values are compared by the server (LDAP compare), with the attribute's
        /// matching rule; following the modifications compares them byte for byte.
        /// </summary>
        private static async Task<bool> HoldsAsync(IPooledLdapConnection connection, ModifyEntry modify, CancellationToken ct)
        {
            foreach (IGrouping<string, AttributeModification> modificationsByAttribute in modify.Modifications.GroupBy(static m => m.Attribute, StringComparer.OrdinalIgnoreCase))
            {
                List<byte[]>? exact = null; // every value, once a replace or a whole delete says what they are
                List<byte[]> present = [], absent = [];
                foreach (AttributeModification modification in modificationsByAttribute)
                {
                    switch (modification.Kind)
                    {
                        case ModificationKind.Replace:
                            exact = [.. modification.Values];
                            break;
                        case ModificationKind.Delete when modification.Values.Count == 0:
                            exact = [];
                            break;
                        case ModificationKind.Add when exact is not null:
                            exact.AddRange(modification.Values.Where(v => !Contains(exact, v)));
                            break;
                        case ModificationKind.Delete when exact is not null:
                            _ = exact.RemoveAll(v => Contains(modification.Values, v));
                            break;
                        case ModificationKind.Add:
                            present.AddRange(modification.Values);
                            _ = absent.RemoveAll(v => Contains(modification.Values, v));
                            break;
                        default:
                            absent.AddRange(modification.Values);
                            _ = present.RemoveAll(v => Contains(modification.Values, v));
                            break;
                    }
                }
                bool holds = exact is not null
                    ? await CountValuesAsync(connection, modify.Dn, modificationsByAttribute.Key, ct) == exact.Count
                        && await HasAllAsync(connection, modify.Dn, modificationsByAttribute.Key, exact, ct)
                    : await HasAllAsync(connection, modify.Dn, modificationsByAttribute.Key, present, ct)
                        && !await HasAnyAsync(connection, modify.Dn, modificationsByAttribute.Key, absent, ct);
                if (!holds)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>A read of no attributes: only whether the entry exists.</summary>
        private static readonly string[] NoAttributes = ["1.1"];

        /// <summary>How many values the entry's attribute has (0 when it has none); null when the entry is gone, which no count matches.</summary>
        private static async Task<int?> CountValuesAsync(IPooledLdapConnection connection, string dn, string attribute, CancellationToken ct)
        {
            LdapEntry? entry = await connection.ReadAsync(dn, [attribute], ct);
            if (entry is null)
            {
                return null;
            }
            LdapAttributeSet attributes = entry.GetAttributeSet();
            if (attributes.TryGetValue(attribute, out LdapAttribute? values))
            {
                return values.Size();
            }
            // Asked for by OID or another of its names, the attribute comes back under its schema name. Only one was asked for.
            return attributes.Count == 1 ? attributes.Single().Value.Size() : 0;
        }

        private static bool Contains(IEnumerable<byte[]> values, byte[] value) => values.Any(v => v.AsSpan().SequenceEqual(value));

        private static async Task<bool> HasAllAsync(IPooledLdapConnection connection, string dn, string attribute, IEnumerable<byte[]> values, CancellationToken ct)
        {
            foreach (byte[] value in values)
            {
                if (!await connection.HasValueAsync(dn, attribute, value, ct))
                {
                    return false;
                }
            }
            return true;
        }

        private static async Task<bool> HasAnyAsync(IPooledLdapConnection connection, string dn, string attribute, IEnumerable<byte[]> values, CancellationToken ct)
        {
            foreach (byte[] value in values)
            {
                if (await connection.HasValueAsync(dn, attribute, value, ct))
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