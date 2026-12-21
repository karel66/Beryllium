using System.Collections.Concurrent;

using Beryllium.API;
using Beryllium.Diagnostics;

using Novell.Directory.Ldap;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// Checks events against their filter's LDAP filter as they arrive, on a dedicated thread with one LDAP connection,
    /// and hands those that pass to the filter's delivery workers (<see cref="FilterPipeline.Deliver"/>). Checking on
    /// arrival, rather than when the handler is ready, means a change is judged against the entry as it was then: a
    /// handler that is down for hours does not make earlier changes look like changes to an entry since deleted or
    /// renamed. Events that do not pass are never written to disk.
    ///
    /// Events are kept in memory while they wait here (the queue is bounded, and the event reader waits when it is full).
    /// When a session ends, those not checked yet are checked first by the next session; they are also saved to disk
    /// unchecked, as they are when the service stops, and checked when read back. A crash loses those not saved yet.
    /// </summary>
    internal sealed class FilterChecker : IQueueGauge, IDisposable
    {
        /// <summary>Events a checker queues before the event reader waits for it.</summary>
        internal const int Capacity = 10_000;

        /// <summary>
        /// Sessions an event may end (by failing its filter check) before it is dropped, so one event cannot block its
        /// filter. Server-wide errors (connection lost, timeouts, server busy or unavailable, failing to reconnect) do not
        /// count: they say nothing about the event.
        /// </summary>
        internal const int MaxAttempts = 3;

        private readonly Func<CancellationToken, Task<LdapConnection>>? _connect;
        private readonly ILogger _logger;
        private readonly CancellationTokenSource _session;
        private readonly Action? _onFault;
        private readonly LdapSearchConstraints _constraints;
        private readonly BlockingCollection<CheckItem> _queue;
        private readonly ConcurrentQueue<CheckItem> _restored = new();
        private readonly List<CheckItem> _overflow = [];
        private readonly Thread _thread;
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Used by the checker thread only.
        private readonly Dictionary<string, (FilterCheckResult Check, string? UnreadableReason)> _lastChecks = new(StringComparer.Ordinal); // LDAP filter → outcome, and why the entry could not be read
        private ClassifiedEvent? _lastChange;
        private volatile LdapConnection? _reader;
        private volatile bool _started;
        private volatile bool _halted;
        private volatile CheckItem? _current;
        private bool _reconnectFailed;

        /// <param name="reader">Connection for the filter check (null: every change is taken as matching, for tests).</param>
        /// <param name="connect">Opens a new connection when the current one has dropped (idle timeout, firewall).</param>
        /// <param name="session">Cancelled to stop the checker; also cancelled on fault when <paramref name="onFault"/> is null.</param>
        /// <param name="checkTimeout">Longest a filter check may take, so a half-open connection cannot hang the checker.</param>
        /// <param name="onFault">Called when the checker fails, so the monitor can end the stream.</param>
        public FilterChecker(LdapConnection? reader, Func<CancellationToken, Task<LdapConnection>>? connect, ILogger logger,
            CancellationTokenSource session, TimeSpan? checkTimeout = null, Action? onFault = null, int lane = 0, int lanes = 1,
            int capacity = Capacity)
        {
            this.Name = lanes > 1 ? $"#{lane + 1}" : "#1";
            this._reader = reader;
            this._connect = connect;
            this._logger = logger;
            this._session = session;
            this._onFault = onFault;
            TimeSpan timeout = checkTimeout ?? TimeSpan.FromSeconds(30);
            this._constraints = new LdapSearchConstraints
            {
                MaxResults = 0,
                ReferralFollowing = false,
                // Client-side limit only: it fails with LdapTimeout, which is retried on a new connection.
                // A server-side limit would fail with TimeLimitExceeded instead and end the session.
                TimeLimit = (int)timeout.TotalMilliseconds,
                ServerTimeLimit = 0,
            };
            this._queue = new BlockingCollection<CheckItem>(capacity);
            this._thread = new Thread(RunThread) { IsBackground = true, Name = $"Filter check {this.Name}" };
        }

        /// <summary>Replaces the LDAP search (tests): the outcome of checking a change against a filter.</summary>
        internal Func<FilterPipeline, ClassifiedEvent, CancellationToken, Task<FilterCheckResult>>? CheckOverride { get; init; }

        /// <summary>"#1", "#2", ...: which checker, for logs.</summary>
        public string Name { get; }

        /// <summary>The error that stopped the checker (an LDAP problem in the filter check), if any.</summary>
        public Exception? Fault { get; private set; }

        public bool IsAlive => this._started && this._thread.IsAlive;

        /// <summary>Events waiting for the check.</summary>
        public int Pending
        {
            get
            {
                lock (this._overflow)
                {
                    return this._restored.Count + this._queue.Count + this._overflow.Count;
                }
            }
        }

        /// <summary>
        /// Queues an event; waits while the queue is full. Once the checker is stopping (or has failed) the event is kept
        /// aside instead, and saved with the other leftovers (<see cref="TakeLeftovers"/>).
        /// </summary>
        public void Post(CheckItem item)
        {
            try
            {
                if (this._queue.TryAdd(item, Timeout.Infinite, this._session.Token))
                {
                    return;
                }
            }
            catch (OperationCanceledException) { }
            catch (InvalidOperationException) { } // completed: no more checks this session
            lock (this._overflow)
            {
                this._overflow.Add(item);
            }
        }

        /// <summary>Queues an event read back from disk. Not bounded; call before <see cref="Start"/>.</summary>
        public void Restore(CheckItem item) => this._restored.Enqueue(item);

        public void Start()
        {
            this._thread.Start();
            this._started = true;
        }

        /// <summary>No more events; the checker finishes the queued ones and stops.</summary>
        public void Complete() => this._queue.CompleteAdding();

        /// <summary>
        /// Completes when the thread has finished; completed at once for a checker that was never started. Never faults.
        /// The checker keeps a thread of its own because Novell's SearchAsync is not async underneath: it waits for the
        /// server's answer in Monitor.Wait, which on the thread pool would hold a pool thread for every check.
        /// </summary>
        public Task Completion => this._started ? this._done.Task : Task.CompletedTask;

        /// <summary>Drops the connection, so a check blocked on a dead connection fails at once.</summary>
        public void Abort()
        {
            try { this._reader?.Disconnect(); } catch { /* already broken */ }
        }

        /// <summary>Completes when the thread has finished, even if it has not started yet (unlike <see cref="Completion"/>).</summary>
        internal Task Finished => this._done.Task;

        /// <summary>
        /// The events not checked, in event order: the one being checked when the checker stopped, then those queued
        /// (without places held for renames on other checkers: the rename itself is among that checker's leftovers). Call
        /// once the thread has finished.
        /// </summary>
        public List<CheckItem> TakeLeftovers()
        {
            List<CheckItem> leftovers = [];
            if (this._current is { } current)
            {
                leftovers.Add(current);
            }

            this._current = null;
            while (this._restored.TryDequeue(out CheckItem? restored))
            {
                leftovers.Add(restored);
            }

            while (this._queue.TryTake(out CheckItem? queued))
            {
                leftovers.Add(queued);
            }

            lock (this._overflow)
            {
                leftovers.AddRange(this._overflow);
                this._overflow.Clear();
            }
            _ = leftovers.RemoveAll(static i => i.IsRenameBarrier);
            return leftovers;
        }

        private void RunThread()
        {
            try
            {
                CheckQueue();
            }
            finally
            {
                _ = this._done.TrySetResult();
            }
        }

        private void CheckQueue()
        {
            CancellationToken ct = this._session.Token;
            try
            {
                while (!ct.IsCancellationRequested && !this._halted && this._restored.TryDequeue(out CheckItem? restored))
                {
                    CheckInTurn(restored, ct);
                }

                if (this._halted)
                {
                    return;
                }

                foreach (CheckItem item in this._queue.GetConsumingEnumerable(ct))
                {
                    CheckInTurn(item, ct);
                    if (this._halted)
                    {
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                this.Fault = ex;
                this._logger.LogError(ex, "Filter check {Checker} failed; ending the session", this.Name);
                this._queue.CompleteAdding(); // an event reader waiting on a full queue moves on
                if (this._current is { } failed && !this._reconnectFailed && CountsAgainstEvent(ex))
                {
                    CountFailure(failed, ex.Message);
                }

                if (this._onFault is not null)
                {
                    this._onFault();
                }
                else
                {
                    try { this._session.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
        }

        /// <summary>
        /// Checks an event when its turn comes; a rename barrier instead waits for the rename's check on the other checker.
        /// </summary>
        private void CheckInTurn(CheckItem item, CancellationToken ct)
        {
            this._current = item; // kept if the check does not finish, for TakeLeftovers
            if (item.WaitForRenameCheck is { } renameCheck)
            {
                // The rename this barrier stands for is checked on another checker. If that one stops first, the rename is
                // among its leftovers, so this checker stops too: the entry's later events are saved after it.
                _ = Task.WhenAny(renameCheck, item.RenameChecker!.Finished).WaitAsync(ct).GetAwaiter().GetResult();
                if (!renameCheck.IsCompleted)
                {
                    this._logger.LogDebug("Filter check {Checker}: stopping, the check of a rename on {Other} did not finish", this.Name, item.RenameChecker.Name);
                    this._queue.CompleteAdding(); // an event reader waiting on a full queue moves on
                    this._halted = true;
                    return;
                }
            }
            else
            {
                CheckAndRouteAsync(item, ct).GetAwaiter().GetResult();
                _ = (item.RenameCheckCompleted?.TrySetResult());
            }
            this._current = null;
        }

        /// <summary>
        /// Counts a session the event ended (saving it first, so it is retried next session); drops it after
        /// <see cref="MaxAttempts"/> failures. Counting needs the spool: without one the event is dropped at once, since
        /// the next session would check it first and fail again, ending every session.
        /// </summary>
        private void CountFailure(CheckItem item, string error)
        {
            if (item.Pipeline.Spool is not { } spool)
            {
                this._logger.LogError("[{Filter}] Dropping {EventType} on {Dn} ({EventId}): its filter check failed, and without " +
                                      "PersistPendingEvents it cannot be retried", item.Pipeline.Name, item.Event.TypeName, item.Event.Change.Dn, item.Event.Timestamp);
                this._current = null;
                return;
            }

            PendingEvent e = item.Event;
            if (e.Sequence == 0)
            {
                e = item.Pipeline.SaveUnchecked(e);
                if (e.Sequence == 0)
                {
                    return;
                }

                this._current = item with { Event = e };
            }
            if (spool.IncrementCheckFailureCount(e) < MaxAttempts)
            {
                return;
            }

            this._logger.LogError("[{Filter}] Dropping {EventType} on {Dn} ({EventId}): its filter check failed {Attempts} times; " +
                             "moved to poison_events", item.Pipeline.Name, e.TypeName, e.Change.Dn, e.Timestamp, MaxAttempts);
            spool.Poison(e, $"Filter check failed {MaxAttempts} times; last error: {error}");
            this._current = null;
        }

        /// <summary>Checks an event and hands it to its filter's workers, or discards it when it does not pass.</summary>
        private async Task CheckAndRouteAsync(CheckItem item, CancellationToken ct)
        {
            (FilterPipeline pipeline, PendingEvent e) = item;
            if (e.Checked && e.Sequence > 0)
            {
                pipeline.Deliver(e); // passed its check before it was saved: not checked again
                return;
            }

            ClassifiedEvent change = e.Change;
            if (change.ChangeType == DirectoryChangeType.Delete)
            {
                pipeline.Deliver(e); // the entry is gone, so there is nothing to check the filter on: reported on scope alone
                return;
            }

            FilterCheckResult check = e.AfterDelete ? FilterCheckResult.Gone : await CheckSharedAsync(pipeline, change, ct);
            if (!ShouldReport(change, check))
            {
                this._logger.LogDebug("[{Filter}] {ChangeType} on {Dn} skipped: {Check} ({LdapFilter})",
                    pipeline.Name, change.ChangeType, change.Dn, check, pipeline.LdapFilter);
                pipeline.Discard(e);
                return;
            }
            pipeline.Deliver(e);
        }

        /// <summary>
        /// The check of a change against a filter, searched once per event: the event reader queues an event for each
        /// filter it concerns, one after the other on the entry's checker, so filters with the same LDAP filter share the
        /// answer. Only for the same event: an answer is not kept for the entry's next change, which may be the one that
        /// makes it match or not. An entry that cannot be read is logged for each filter, shared answer or not, so each
        /// filter's trace file says why its change was reported on scope alone.
        /// </summary>
        private async Task<FilterCheckResult> CheckSharedAsync(FilterPipeline pipeline, ClassifiedEvent change, CancellationToken ct)
        {
            if (!ReferenceEquals(change, this._lastChange))
            {
                this._lastChange = change;
                this._lastChecks.Clear();
            }
            else if (this._lastChecks.TryGetValue(pipeline.LdapFilter, out (FilterCheckResult Check, string? UnreadableReason) known))
            {
                WarnIfUnreadable(pipeline, change.Dn, known.Check, known.UnreadableReason);
                return known.Check;
            }

            (FilterCheckResult Check, string? UnreadableReason) outcome = this.CheckOverride is { } checkOverride
                ? (await checkOverride(pipeline, change, ct), null)
                : await SearchWithReconnectAsync(pipeline, change, ct);
            this._lastChecks[pipeline.LdapFilter] = outcome;
            WarnIfUnreadable(pipeline, change.Dn, outcome.Check, outcome.UnreadableReason);
            return outcome.Check;
        }

        private void WarnIfUnreadable(FilterPipeline pipeline, string dn, FilterCheckResult check, string? reason)
        {
            if (check == FilterCheckResult.Unreadable)
            {
                this._logger.LogWarning("[{Filter}] Cannot read {Dn} to check the filter ({Reason}); reporting on scope alone",
                    pipeline.Name, dn, reason ?? "no reason given");
            }
        }

        /// <summary>False for errors that would fail on any event: see <see cref="ServerErrors"/>, and I/O errors.</summary>
        internal static bool CountsAgainstEvent(Exception ex) => ex switch
        {
            LdapException ldap => !ServerErrors.Contains(ldap.ResultCode),
            IOException or System.Net.Sockets.SocketException or ObjectDisposedException => false,
            _ => true,
        };

        /// <summary>
        /// LDAP result codes about the server or the connection, not the entry checked: they would fail on any event, so
        /// they never count toward dropping one.
        /// </summary>
        internal static readonly HashSet<int> ServerErrors =
        [
            LdapException.ServerDown,
            LdapException.ConnectError,
            LdapException.LdapTimeout,
            LdapException.Busy,
            LdapException.Unavailable,
            LdapException.Other,
            LdapException.OperationsError,
            LdapException.InvalidCredentials,
            LdapException.AdminLimitExceeded,
            LdapException.TimeLimitExceeded,
            LdapException.FilterError, // the filter itself (checked at startup), the same for every event
        ];

        /// <summary>
        /// Whether a change is reported after the filter check. Entries that cannot be read are reported on scope alone.
        /// Value and other events on an entry that is gone are skipped: deleting an entry sends DeleteEntry followed by
        /// a DeleteValue for every value, and each would otherwise be reported. (Value events on the old DN of an entry
        /// renamed or moved since are skipped the same way; the rename or move itself is reported.) Since events are
        /// checked as they arrive, "since" means within moments of the change, not after a delivery backlog.
        /// </summary>
        internal static bool ShouldReport(ClassifiedEvent change, FilterCheckResult check) => check switch
        {
            FilterCheckResult.NoMatch => false,
            FilterCheckResult.Gone => change.ChangeType is not (DirectoryChangeType.Modify or DirectoryChangeType.Other),
            _ => true,
        };

        /// <summary>
        /// LDAP result codes that concern one entry only (no rights, held on another server, ...). The filter
        /// cannot be checked then, so the event is reported on scope alone; any other error stops the checker.
        /// </summary>
        internal static readonly HashSet<int> EntryLevelErrors =
        [
            LdapException.Referral,
            LdapException.InappropriateMatching,
            LdapException.AliasProblem,
            LdapException.AliasDereferencingProblem,
            LdapException.InappropriateAuthentication,
            LdapException.InsufficientAccessRights,
            LdapException.UnwillingToPerform,
        ];

        /// <summary>
        /// Result codes of a connection that has dropped (idle timeout, firewall, server restart). The checker opens a
        /// new connection and tries once more before it gives up and ends the session.
        /// </summary>
        internal static readonly HashSet<int> ConnectionErrors =
        [
            LdapException.ServerDown,
            LdapException.ConnectError,
            LdapException.LdapTimeout,
        ];

        /// <summary>
        /// Searches the entry with the filter, reconnecting once when the connection is lost. Also returns why the entry
        /// could not be read, for <see cref="FilterCheckResult.Unreadable"/>.
        /// </summary>
        private async Task<(FilterCheckResult Check, string? UnreadableReason)> SearchWithReconnectAsync(FilterPipeline pipeline, ClassifiedEvent change,
            CancellationToken ct)
        {
            if (this._reader is null)
            {
                return (FilterCheckResult.Match, null);
            }

            // A filter that matches everything only needs to know whether a value event's entry still exists
            // (see ShouldReport); other changes are taken as they are.
            if (pipeline.MatchAll && change.ChangeType is not (DirectoryChangeType.Modify or DirectoryChangeType.Other))
            {
                return (FilterCheckResult.Match, null);
            }

            if (!this._reader.Connected && this._connect is not null)
            {
                await ReconnectAsync("not connected", ct);
            }

            try
            {
                return await SearchAsync(pipeline, change.Dn, ct);
            }
            catch (LdapException ex) when (ConnectionErrors.Contains(ex.ResultCode) && this._connect is not null)
            {
                await ReconnectAsync($"LDAP result {ex.ResultCode}: {ex.LdapErrorMessage ?? ex.Message}", ct);
                return await SearchAsync(pipeline, change.Dn, ct); // a second failure stops the checker
            }
        }

        private async Task ReconnectAsync(string reason, CancellationToken ct)
        {
            this._logger.LogInformation("Filter check {Checker}: LDAP connection lost ({Reason}); reconnecting", this.Name, reason);
            try { this._reader?.Dispose(); } catch { /* already broken */ }
            this._reader = null;
            LdapConnection reader;
            try
            {
                reader = await this._connect!(ct);
            }
            catch
            {
                this._reconnectFailed = true; // the server or the bind account is the problem, not the event
                throw;
            }
            this._reader = reader;
            if (ct.IsCancellationRequested)
            {
                // Abort may have run while connecting and missed this connection.
                try { reader.Disconnect(); } catch { /* ignore */ }
                ct.ThrowIfCancellationRequested();
            }
        }

        private async Task<(FilterCheckResult Check, string? UnreadableReason)> SearchAsync(FilterPipeline pipeline, string dn, CancellationToken ct)
        {
            try
            {
                ILdapSearchResults results = await this._reader!.SearchAsync(dn, LdapConnection.ScopeBase, pipeline.LdapFilter, ["1.1"],
                    false, this._constraints, ct);

                // Read to the end so the search completes cleanly; a base search returns at most one entry.
                bool found = false;
                while (await results.HasMoreAsync(ct))
                {
                    try { _ = await results.NextAsync(ct); found = true; }
                    catch (LdapReferralException) { /* continuation reference, not an entry */ }
                }
                return (found ? FilterCheckResult.Match : FilterCheckResult.NoMatch, null);
            }
            catch (LdapException ex) when (ex.ResultCode is LdapException.NoSuchObject or LdapException.InvalidDnSyntax)
            {
                return (FilterCheckResult.Gone, null);
            }
            catch (LdapException ex) when (EntryLevelErrors.Contains(ex.ResultCode))
            {
                // Logged by CheckSharedAsync, for each filter that shares this search.
                return (FilterCheckResult.Unreadable, $"LDAP result {ex.ResultCode}: {ex.LdapErrorMessage ?? ex.Message}");
            }
        }

        public void Dispose()
        {
            try { this._reader?.Dispose(); } catch { /* ignore */ }
            this._queue.Dispose();
        }
    }
}