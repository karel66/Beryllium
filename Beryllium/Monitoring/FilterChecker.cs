using System.Collections.Concurrent;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Ldap;

using Novell.Directory.Ldap;

namespace Beryllium.Monitoring
{
    /// <summary>Outcome of checking an entry against a filter's LDAP filter.</summary>
    internal enum FilterCheck
    {
        /// <summary>The entry matches (or the filter matches everything).</summary>
        Match,
        /// <summary>The entry exists and does not match.</summary>
        NoMatch,
        /// <summary>No entry at that DN any more: deleted, renamed or moved since the event.</summary>
        Gone,
        /// <summary>The entry cannot be checked (no rights, referral, ...), or the change is a delete.</summary>
        Unreadable,
    }

    /// <summary>An event waiting for the filter check of one filter.</summary>
    internal sealed record CheckItem(FilterGroup Group, PendingEvent Event)
    {
        /// <summary>Place in the order events reached the check stage, so leftovers of all checkers are saved in that order.</summary>
        public long Order { get; init; }

        /// <summary>A rename checked on another checker than its new DN's: completed once it is delivered or discarded.</summary>
        public TaskCompletionSource? Done { get; init; }

        /// <summary>
        /// Not an event but a place held on the new DN's checker for a rename checked on <see cref="Holder"/>: the
        /// entry's later events wait here until <see cref="Hold"/> completes.
        /// </summary>
        public Task? Hold { get; init; }

        /// <summary>The checker that has the rename <see cref="Hold"/> waits for.</summary>
        public FilterChecker? Holder { get; init; }
    }

    /// <summary>
    /// The first stage of the pipeline: <see cref="FilterChecker"/> threads shared by all filters. Each event goes to the
    /// thread chosen by its entry's DN, so an entry's events are checked in event order, whatever the filter. A rename or
    /// move whose old and new DN fall to different threads is checked on the old DN's thread, after the entry's earlier
    /// events, while the new DN's thread holds its place: the entry's later events wait there until the rename is
    /// delivered. (Otherwise a modify of the old DN and the rename that follows it could overtake each other, even with one
    /// delivery worker.)
    /// </summary>
    internal sealed class CheckStage
    {
        private readonly FilterChecker[] _checkers;
        private long _order;

        public CheckStage(IReadOnlyList<FilterChecker> checkers)
        {
            if (checkers.Count == 0)
            {
                throw new ArgumentException("At least one filter checker is needed.", nameof(checkers));
            }

            this._checkers = [.. checkers];
        }

        public IReadOnlyList<FilterChecker> Checkers => this._checkers;

        /// <summary>Queues a new event for the filter check. Waits while the checker's queue is full. Called by one thread.</summary>
        public void Post(FilterGroup group, PendingEvent e) => Queue(group, e, static (c, item) => c.Post(item));

        /// <summary>
        /// Queues an event read back from disk, ahead of new ones; one that passed its check before goes on without a new
        /// one, but in its place. Call before the checkers start.
        /// </summary>
        public void Restore(FilterGroup group, PendingEvent e) => Queue(group, e, static (c, item) => c.Restore(item));

        private void Queue(FilterGroup group, PendingEvent e, Action<FilterChecker, CheckItem> add)
        {
            CheckItem item = new(group, e) { Order = Interlocked.Increment(ref this._order) };
            FilterChecker checker = CheckerOf(e.Change.Dn);
            if (e.Change.PreviousDn is { } previous && CheckerOf(previous) is var old && old != checker)
            {
                // The new DN's checker holds the place first, so none of the entry's later events gets past it.
                TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                add(checker, item with { Hold = done.Task, Holder = old });
                add(old, item with { Done = done });
                return;
            }

            add(checker, item);
        }

        /// <summary>
        /// The leftovers of all checkers (<see cref="FilterChecker.TakeLeftovers"/>) in the order the events arrived, so
        /// they are saved, and read back, in that order.
        /// </summary>
        public static List<CheckItem> InOrder(IEnumerable<List<CheckItem>> leftovers) =>
            [.. leftovers.SelectMany(static l => l).OrderBy(static i => i.Order)];

        private FilterChecker CheckerOf(string dn) => this._checkers[FilterGroup.LaneOf(dn, this._checkers.Length)];
    }

    /// <summary>
    /// Checks events against their filter's LDAP filter as they arrive, on a dedicated thread with one LDAP connection,
    /// and hands those that pass to the filter's delivery workers (<see cref="FilterGroup.Deliver"/>). Checking on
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

        /// <summary>
        /// How long after a delete the entry's value removals are taken as gone without a search. eDirectory follows
        /// DeleteEntry with a DeleteValue for every value, all at once; the limit only keeps the list of deleted entries
        /// short (a re-created entry clears it at once, see <see cref="Track"/>).
        /// </summary>
        internal static readonly TimeSpan GoneFor = TimeSpan.FromSeconds(2);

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
        private readonly TimeProvider _time;
        // Used by the checker thread only. An entry's events are all checked on one thread, in event order.
        private readonly Dictionary<string, DateTimeOffset> _deleted = new(DN.Comparer); // entry → until when
        private readonly Dictionary<string, FilterCheck> _lastChecks = new(StringComparer.Ordinal); // LDAP filter → outcome
        private ClassifiedEvent? _lastChange;
        private volatile LdapConnection? _reader;
        private volatile bool _started;
        private volatile bool _halted;
        private volatile CheckItem? _current;
        private bool _reconnectFailed;
        private string? _lastError;

        /// <param name="reader">Connection for the filter check (null: every change is taken as matching, for tests).</param>
        /// <param name="connect">Opens a new connection when the current one has dropped (idle timeout, firewall).</param>
        /// <param name="session">Cancelled to stop the checker; also cancelled on fault when <paramref name="onFault"/> is null.</param>
        /// <param name="checkTimeout">Longest a filter check may take, so a half-open connection cannot hang the checker.</param>
        /// <param name="onFault">Called when the checker fails, so the monitor can end the stream.</param>
        public FilterChecker(LdapConnection? reader, Func<CancellationToken, Task<LdapConnection>>? connect, ILogger logger,
            CancellationTokenSource session, TimeSpan? checkTimeout = null, Action? onFault = null, int lane = 0, int lanes = 1,
            int capacity = Capacity, TimeProvider? time = null)
        {
            this.Name = lanes > 1 ? $"#{lane + 1}" : "#1";
            this._reader = reader;
            this._connect = connect;
            this._logger = logger;
            this._session = session;
            this._onFault = onFault;
            this._time = time ?? TimeProvider.System;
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
            this._thread = new Thread(Run) { IsBackground = true, Name = $"Filter check {this.Name}" };
        }

        /// <summary>Replaces the LDAP search (tests): the outcome of checking a change against a filter.</summary>
        internal Func<FilterGroup, ClassifiedEvent, CancellationToken, Task<FilterCheck>>? CheckOverride { get; init; }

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
            List<CheckItem> left = [];
            if (this._current is { } current)
            {
                left.Add(current);
            }

            this._current = null;
            while (this._restored.TryDequeue(out CheckItem? restored))
            {
                left.Add(restored);
            }

            while (this._queue.TryTake(out CheckItem? queued))
            {
                left.Add(queued);
            }

            lock (this._overflow)
            {
                left.AddRange(this._overflow);
                this._overflow.Clear();
            }
            _ = left.RemoveAll(static i => i.Hold is not null);
            return left;
        }

        private void Run()
        {
            try
            {
                RunChecks();
            }
            finally
            {
                _ = this._done.TrySetResult();
            }
        }

        private void RunChecks()
        {
            CancellationToken ct = this._session.Token;
            try
            {
                while (!ct.IsCancellationRequested && !this._halted && this._restored.TryDequeue(out CheckItem? restored))
                {
                    Check(restored, ct);
                }

                if (this._halted)
                {
                    return;
                }

                foreach (CheckItem item in this._queue.GetConsumingEnumerable(ct))
                {
                    Check(item, ct);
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
                this._lastError = ex.Message;
                if (this._current is { } failed && !this._reconnectFailed && CountsAgainstEvent(ex))
                {
                    CountFailure(failed);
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

        private void Check(CheckItem item, CancellationToken ct)
        {
            this._current = item; // kept if the check does not finish, for TakeLeftovers
            if (item.Hold is { } hold)
            {
                // The rename this place is held for is checked on another checker. If that one stops first, the rename is
                // among its leftovers, so this checker stops too: the entry's later events are saved after it.
                _ = Task.WhenAny(hold, item.Holder!.Finished).WaitAsync(ct).GetAwaiter().GetResult();
                if (!hold.IsCompleted)
                {
                    this._logger.LogDebug("Filter check {Checker}: stopping, the check of a rename on {Other} did not finish", this.Name, item.Holder.Name);
                    this._queue.CompleteAdding(); // an event reader waiting on a full queue moves on
                    this._halted = true;
                    return;
                }

                Track(item.Event.Change); // the new DN's events are checked here
            }
            else
            {
                CheckAsync(item, ct).GetAwaiter().GetResult();
                _ = (item.Done?.TrySetResult());
            }
            this._current = null;
        }

        /// <summary>
        /// Counts a session the event ended (saving it first, so it is retried next session); drops it after
        /// <see cref="MaxAttempts"/> failures. Counting needs the spool: without one the event is dropped at once, since
        /// the next session would check it first and fail again, ending every session.
        /// </summary>
        private void CountFailure(CheckItem item)
        {
            if (item.Group.Spool is not { } spool)
            {
                this._logger.LogError("[{Filter}] Dropping {EventType} on {Dn} ({EventId}): its filter check failed, and without " +
                                      "PersistPendingEvents it cannot be retried", item.Group.Name, item.Event.TypeName, item.Event.Change.Dn, item.Event.Timestamp);
                this._current = null;
                return;
            }

            PendingEvent e = item.Event;
            if (e.Sequence == 0)
            {
                e = item.Group.SaveUnchecked(e);
                if (e.Sequence == 0)
                {
                    return;
                }

                this._current = item with { Event = e };
            }
            if (spool.RecordFailure(e) < MaxAttempts)
            {
                return;
            }

            this._logger.LogError("[{Filter}] Dropping {EventType} on {Dn} ({EventId}): its filter check failed {Attempts} times; " +
                             "moved to poison_events", item.Group.Name, e.TypeName, e.Change.Dn, e.Timestamp, MaxAttempts);
            spool.Poison(e, $"Filter check failed {MaxAttempts} times; last error: {this._lastError}");
            this._current = null;
        }

        private async Task CheckAsync(CheckItem item, CancellationToken ct)
        {
            (FilterGroup? group, PendingEvent? e) = item;
            Track(e.Change);
            if (e.Checked && e.Sequence > 0)
            {
                group.Deliver(e); // passed its check before it was saved: not checked again
                return;
            }

            ClassifiedEvent change = e.Change;
            FilterCheck check = change.ChangeType == DirectoryChangeType.Delete ? FilterCheck.Unreadable
                : IsRemovalAfterDelete(change) ? FilterCheck.Gone
                : await CheckOnceAsync(group, change, ct);
            if (!ShouldReport(change, check))
            {
                this._logger.LogDebug("[{Filter}] {ChangeType} on {Dn} skipped: {Check} ({LdapFilter})",
                    group.Name, change.ChangeType, change.Dn, check, group.LdapFilter);
                group.Discard(e);
                return;
            }
            group.Deliver(e);
        }

        /// <summary>
        /// The check of a change against a filter, searched once per event: the event reader queues an event for each
        /// filter it concerns, one after the other on the entry's checker, so filters with the same LDAP filter share the
        /// answer. Only for the same event: an answer is not kept for the entry's next change, which may be the one that
        /// makes it match or not.
        /// </summary>
        private async Task<FilterCheck> CheckOnceAsync(FilterGroup group, ClassifiedEvent change, CancellationToken ct)
        {
            if (!ReferenceEquals(change, this._lastChange))
            {
                this._lastChange = change;
                this._lastChecks.Clear();
            }
            else if (this._lastChecks.TryGetValue(group.LdapFilter, out FilterCheck known))
            {
                return known;
            }

            FilterCheck check = this.CheckOverride is { } checkOverride ? await checkOverride(group, change, ct)
                : await CheckFilterAsync(group, change, ct);
            this._lastChecks[group.LdapFilter] = check;
            return check;
        }

        /// <summary>
        /// Notes deletes, so the value removals eDirectory sends after a DeleteEntry are skipped without a search that
        /// would only answer "no such object" (<see cref="IsRemovalAfterDelete"/>). Anything showing that the entry
        /// exists again (a create, a rename or move onto the DN, a value added) clears the note at once.
        /// </summary>
        private void Track(ClassifiedEvent change)
        {
            if (change.ChangeType == DirectoryChangeType.Delete)
            {
                DateTimeOffset now = this._time.GetUtcNow();
                if (this._deleted.Count >= 1024)
                {
                    foreach (KeyValuePair<string, DateTimeOffset> old in this._deleted.Where(d => d.Value <= now).ToList())
                    {
                        _ = this._deleted.Remove(old.Key);
                    }
                }

                this._deleted[change.Dn] = now + GoneFor;
            }
            else if (this._deleted.Count > 0
                     && (change.ChangeType is DirectoryChangeType.Add or DirectoryChangeType.ModDn
                         || change.Attribute is { Kind: AttributeChangeKind.Added }))
            {
                _ = this._deleted.Remove(change.Dn);
            }
        }

        /// <summary>A value removal on an entry deleted moments before: gone, as a search would say.</summary>
        private bool IsRemovalAfterDelete(ClassifiedEvent change)
        {
            if (change.ChangeType != DirectoryChangeType.Modify || change.Attribute is not { Kind: AttributeChangeKind.Removed }
                || !this._deleted.TryGetValue(change.Dn, out DateTimeOffset until))
            {
                return false;
            }

            if (this._time.GetUtcNow() < until)
            {
                return true;
            }

            _ = this._deleted.Remove(change.Dn);
            return false;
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
        internal static bool ShouldReport(ClassifiedEvent change, FilterCheck check) => check switch
        {
            FilterCheck.NoMatch => false,
            FilterCheck.Gone => change.ChangeType is not (DirectoryChangeType.Modify or DirectoryChangeType.Other),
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

        private async Task<FilterCheck> CheckFilterAsync(FilterGroup group, ClassifiedEvent change, CancellationToken ct)
        {
            if (this._reader is null)
            {
                return FilterCheck.Match;
            }

            // A filter that matches everything only needs to know whether a value event's entry still exists
            // (see ShouldReport); other changes are taken as they are.
            if (group.MatchAll && change.ChangeType is not (DirectoryChangeType.Modify or DirectoryChangeType.Other))
            {
                return FilterCheck.Match;
            }

            if (!this._reader.Connected && this._connect is not null)
            {
                await ReconnectAsync("not connected", ct);
            }

            try
            {
                return await SearchAsync(group, change.Dn, ct);
            }
            catch (LdapException ex) when (ConnectionErrors.Contains(ex.ResultCode) && this._connect is not null)
            {
                await ReconnectAsync($"LDAP result {ex.ResultCode}: {ex.LdapErrorMessage ?? ex.Message}", ct);
                return await SearchAsync(group, change.Dn, ct); // a second failure stops the checker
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

        private async Task<FilterCheck> SearchAsync(FilterGroup group, string dn, CancellationToken ct)
        {
            try
            {
                ILdapSearchResults results = await this._reader!.SearchAsync(dn, LdapConnection.ScopeBase, group.LdapFilter, ["1.1"],
                    false, this._constraints, ct);

                // Read to the end so the search completes cleanly; a base search returns at most one entry.
                bool found = false;
                while (await results.HasMoreAsync(ct))
                {
                    try { _ = await results.NextAsync(ct); found = true; }
                    catch (LdapReferralException) { /* continuation reference, not an entry */ }
                }
                return found ? FilterCheck.Match : FilterCheck.NoMatch;
            }
            catch (LdapException ex) when (ex.ResultCode is LdapException.NoSuchObject or LdapException.InvalidDnSyntax)
            {
                return FilterCheck.Gone;
            }
            catch (LdapException ex) when (EntryLevelErrors.Contains(ex.ResultCode))
            {
                this._logger.LogWarning("[{Filter}] Cannot read {Dn} to check the filter (LDAP result {Code}: {Message}); reporting on scope alone",
                    group.Name, dn, ex.ResultCode, ex.LdapErrorMessage ?? ex.Message);
                return FilterCheck.Unreadable;
            }
        }

        public void Dispose()
        {
            try { this._reader?.Dispose(); } catch { /* ignore */ }
            this._queue.Dispose();
        }
    }
}