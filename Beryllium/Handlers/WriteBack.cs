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
        /// <summary>Randomness of the waits (tests set it).</summary>
        internal Func<double> Random { get; set; } = System.Random.Shared.NextDouble;

        /// <summary>
        /// Applies <paramref name="records"/> for the driver that reported <paramref name="change"/>, as the writer account. Returns when every record is
        /// applied or failed for good; throws only when stopped.
        /// </summary>
        /// <param name="start">The first record to apply: those before it were done before a restart or a pause of the handlers.</param>
        /// <param name="progress">
        /// Called each time a record is done (applied, or failed for good) and others are left, with the number done. Not
        /// after the last one: the event is then finished.
        /// </param>
        public async Task ApplyAsync(DirectoryChangeEvent change, IReadOnlyList<ChangeRecord> records,
            Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken, int start = 0, Action<int>? progress = null)
        {
            if (start >= records.Count)
            {
                return;
            }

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
                                await RecordWriter.ApplyAsync(connection, records[recordIndex], mayAlreadyBeApplied, ct);
                                metrics?.WriteBackRecords(change.FilterName, records[recordIndex].ChangeType, "applied");
                            }
                            catch (LdapException ex) when (!LdapErrors.IsTransient(ex) && !ct.IsCancellationRequested)
                            {
                                // About this record, not the server: the connection is fine, so go on with the next one.
                                failedCount++;
                                metrics?.WriteBackRecords(change.FilterName, records[recordIndex].ChangeType, "failed");
                                logger.LogError("[{Filter}] Write-back for {ChangeType} {Dn} ({DeliveryId}) as {Account}: {Record} failed with {Error}. " +
                                    "Going on with the {Left} record(s) after it.",
                                    change.FilterName, change.ChangeType, change.Dn, change.DeliveryId, pool.AccountDn, Describe(recordIndex + 1, records[recordIndex]), LdapErrors.Describe(ex),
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
                        change.FilterName, records.Count - start - failedCount, records.Count - start, change.ChangeType, change.Dn, pool.AccountDn,
                        failedCount == 0 ? "" : $"; {failedCount} failed", attempt > 1 ? $" on attempt {attempt}" : "",
                        start > 0 ? $" (the {start} before them were done before a restart or pause)" : "");
                    return;
                }
                catch (Exception ex) when (LdapErrors.IsTransient(ex) && !cancellationToken.IsCancellationRequested)
                {
                    TimeSpan wait = Backoff.Jitter(backoff, maxDelay, this.Random());
                    backoff = Backoff.Double(backoff, maxDelay);
                    logger.Log(attempt == 1 ? LogLevel.Warning : LogLevel.Error,
                        "[{Filter}] Write-back for {ChangeType} {Dn} as {Account} failed at {Record} (attempt {Attempt}): {Error}. " +
                        "{Done} of {Count} record(s) done; trying again from there in {Wait}.",
                        change.FilterName, change.ChangeType, change.Dn, pool.AccountDn, Describe(recordIndex + 1, records[recordIndex]), attempt, LdapErrors.Describe(ex),
                        recordIndex, records.Count, wait);
                    await delay(wait, cancellationToken);
                }
                catch (LdapException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Only a connect or bind gets here (record errors are handled above): nothing more can be written now.
                    for (int i = recordIndex; i < records.Count; i++)
                    {
                        metrics?.WriteBackRecords(change.FilterName, records[i].ChangeType, "failed");
                    }
                    logger.LogError("[{Filter}] Write-back for {ChangeType} {Dn} ({DeliveryId}) as {Account} cannot bind: {Error}. " +
                        "{Applied} of {Count} record(s) applied; the other {Left} are not, and are not tried again.",
                        change.FilterName, change.ChangeType, change.Dn, change.DeliveryId, pool.AccountDn, LdapErrors.Describe(ex),
                        recordIndex - start - failedCount, records.Count - start, records.Count - recordIndex);
                    return;
                }
            }
        }

        /// <summary>Names a record for the log by its number, DN and change type. Never its values.</summary>
        internal static string Describe(int number, ChangeRecord record) => $"record {number} ({record.Dn}, {record.ChangeType})";
    }
}