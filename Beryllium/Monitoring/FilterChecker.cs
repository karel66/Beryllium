using System.Collections.Concurrent;

using Beryllium.API;
using Beryllium.Diagnostics;

using Novell.Directory.Ldap;

namespace Beryllium.Monitoring;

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
internal sealed record CheckItem(FilterGroup Group, PendingEvent Event);

/// <summary>
/// The first stage of the pipeline: <see cref="FilterChecker"/> threads shared by all filters. Each event goes to the
/// thread chosen by its entry's DN, so an entry's events are checked in event order, whatever the filter.
/// </summary>
internal sealed class CheckStage
{
    private readonly FilterChecker[] _checkers;

    public CheckStage(IReadOnlyList<FilterChecker> checkers)
    {
        if (checkers.Count == 0)
        {
            throw new ArgumentException("At least one filter checker is needed.", nameof(checkers));
        }

        _checkers = [.. checkers];
    }

    public IReadOnlyList<FilterChecker> Checkers => _checkers;

    /// <summary>Queues a new event for the filter check. Waits while the checker's queue is full.</summary>
    public void Post(FilterGroup group, PendingEvent e) => CheckerOf(e).Post(new CheckItem(group, e));

    /// <summary>Queues an event read back from disk, ahead of new ones. Call before the checkers start.</summary>
    public void Restore(FilterGroup group, PendingEvent e) => CheckerOf(e).Restore(new CheckItem(group, e));

    private FilterChecker CheckerOf(PendingEvent e) => _checkers[FilterGroup.LaneOf(e.Change.Dn, _checkers.Length)];
}

/// <summary>
/// Checks events against their filter's LDAP filter as they arrive, on a dedicated thread with one LDAP connection,
/// and hands those that pass to the filter's delivery workers (<see cref="FilterGroup.Deliver"/>). Checking on
/// arrival, rather than when the receiver is ready, means a change is judged against the entry as it was then: a
/// receiver that is down for hours does not make earlier changes look like changes to an entry since deleted or
/// renamed. Events that do not pass are never written to disk.
///
/// Events are kept in memory while they wait here (the queue is bounded, and the event reader waits when it is full).
/// When a session ends or the service stops, those not checked yet are saved to disk unchecked and checked when read
/// back. A crash loses them.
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
    private volatile LdapConnection? _reader;
    private volatile bool _started;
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
        int capacity = Capacity)
    {
        Name = lanes > 1 ? $"#{lane + 1}" : "#1";
        _reader = reader;
        _connect = connect;
        _logger = logger;
        _session = session;
        _onFault = onFault;
        var timeout = checkTimeout ?? TimeSpan.FromSeconds(30);
        _constraints = new LdapSearchConstraints
        {
            MaxResults = 0,
            ReferralFollowing = false,
            // Client-side limit only: it fails with LdapTimeout, which is retried on a new connection.
            // A server-side limit would fail with TimeLimitExceeded instead and end the session.
            TimeLimit = (int)timeout.TotalMilliseconds,
            ServerTimeLimit = 0,
        };
        _queue = new BlockingCollection<CheckItem>(capacity);
        _thread = new Thread(Run) { IsBackground = true, Name = $"Filter check {Name}" };
    }

    /// <summary>Replaces the LDAP search (tests): the outcome of checking a change against a filter.</summary>
    internal Func<FilterGroup, ClassifiedEvent, CancellationToken, Task<FilterCheck>>? CheckOverride { get; init; }

    /// <summary>"#1", "#2", ...: which checker, for logs.</summary>
    public string Name { get; }

    /// <summary>The error that stopped the checker (an LDAP problem in the filter check), if any.</summary>
    public Exception? Fault { get; private set; }

    public bool IsAlive => _started && _thread.IsAlive;

    /// <summary>Events waiting for the check.</summary>
    public int Pending
    {
        get
        {
            lock (_overflow)
            {
                return _restored.Count + _queue.Count + _overflow.Count;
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
            if (_queue.TryAdd(item, Timeout.Infinite, _session.Token))
            {
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { } // completed: no more checks this session
        lock (_overflow)
        {
            _overflow.Add(item);
        }
    }

    /// <summary>Queues an event read back from disk. Not bounded; call before <see cref="Start"/>.</summary>
    public void Restore(CheckItem item) => _restored.Enqueue(item);

    public void Start()
    {
        _thread.Start();
        _started = true;
    }

    /// <summary>No more events; the checker finishes the queued ones and stops.</summary>
    public void Complete() => _queue.CompleteAdding();

    /// <summary>
    /// Completes when the thread has finished; completed at once for a checker that was never started. Never faults.
    /// The checker keeps a thread of its own because Novell's SearchAsync is not async underneath: it waits for the
    /// server's answer in Monitor.Wait, which on the thread pool would hold a pool thread for every check.
    /// </summary>
    public Task Completion => _started ? _done.Task : Task.CompletedTask;

    /// <summary>Drops the connection, so a check blocked on a dead connection fails at once.</summary>
    public void Abort()
    {
        try { _reader?.Disconnect(); } catch { /* already broken */ }
    }

    /// <summary>
    /// The events not checked, in event order: the one being checked when the checker stopped, then those queued. Call
    /// once the thread has finished.
    /// </summary>
    public List<CheckItem> TakeLeftovers()
    {
        var left = new List<CheckItem>();
        if (_current is { } current)
        {
            left.Add(current);
        }

        _current = null;
        while (_restored.TryDequeue(out var restored))
        {
            left.Add(restored);
        }

        while (_queue.TryTake(out var queued))
        {
            left.Add(queued);
        }

        lock (_overflow)
        {
            left.AddRange(_overflow);
            _overflow.Clear();
        }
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
            _done.TrySetResult();
        }
    }

    private void RunChecks()
    {
        var ct = _session.Token;
        try
        {
            while (!ct.IsCancellationRequested && _restored.TryDequeue(out var restored))
            {
                Check(restored, ct);
            }

            foreach (var item in _queue.GetConsumingEnumerable(ct))
            {
                Check(item, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Fault = ex;
            _logger.LogError(ex, "Filter check {Checker} failed; ending the session", Name);
            _queue.CompleteAdding(); // an event reader waiting on a full queue moves on
            _lastError = ex.Message;
            if (_current is { } failed && !_reconnectFailed && CountsAgainstEvent(ex))
            {
                CountFailure(failed);
            }

            if (_onFault is not null)
            {
                _onFault();
            }
            else
            {
                try { _session.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void Check(CheckItem item, CancellationToken ct)
    {
        _current = item; // kept if the check does not finish, for TakeLeftovers
        CheckAsync(item, ct).GetAwaiter().GetResult();
        _current = null;
    }

    /// <summary>
    /// Counts a session the event ended (saving it first, so it is retried next session); drops it after
    /// <see cref="MaxAttempts"/> failures. Only possible with a spool.
    /// </summary>
    private void CountFailure(CheckItem item)
    {
        if (item.Group.Spool is not { } spool)
        {
            return;
        }

        var e = item.Event;
        if (e.Sequence == 0)
        {
            e = item.Group.SaveUnchecked(e);
            if (e.Sequence == 0)
            {
                return;
            }

            _current = item with { Event = e };
        }
        if (spool.RecordFailure(e) < MaxAttempts)
        {
            return;
        }

        _logger.LogError("[{Filter}] Dropping {EventType} on {Dn} ({EventId}): its filter check failed {Attempts} times; " +
                         "moved to poison_events", item.Group.Name, e.TypeName, e.Change.Dn, e.Timestamp, MaxAttempts);
        spool.Poison(e, $"Filter check failed {MaxAttempts} times; last error: {_lastError}");
        _current = null;
    }

    private async Task CheckAsync(CheckItem item, CancellationToken ct)
    {
        var (group, e) = item;
        var change = e.Change;
        var check = change.ChangeType == DirectoryChangeType.Delete ? FilterCheck.Unreadable
            : CheckOverride is { } checkOverride ? await checkOverride(group, change, ct)
            : await CheckFilterAsync(group, change, ct);
        if (!ShouldReport(change, check))
        {
            _logger.LogDebug("[{Filter}] {ChangeType} on {Dn} skipped: {Check} ({LdapFilter})",
                group.Name, change.ChangeType, change.Dn, check, group.LdapFilter);
            group.Discard(e);
            return;
        }
        group.Deliver(e);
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
        if (_reader is null)
        {
            return FilterCheck.Match;
        }

        // A filter that matches everything only needs to know whether a value event's entry still exists
        // (see ShouldReport); other changes are taken as they are.
        if (group.MatchAll && change.ChangeType is not (DirectoryChangeType.Modify or DirectoryChangeType.Other))
        {
            return FilterCheck.Match;
        }

        if (!_reader.Connected && _connect is not null)
        {
            await ReconnectAsync("not connected", ct);
        }

        try
        {
            return await SearchAsync(group, change.Dn, ct);
        }
        catch (LdapException ex) when (ConnectionErrors.Contains(ex.ResultCode) && _connect is not null)
        {
            await ReconnectAsync($"LDAP result {ex.ResultCode}: {ex.LdapErrorMessage ?? ex.Message}", ct);
            return await SearchAsync(group, change.Dn, ct); // a second failure stops the checker
        }
    }

    private async Task ReconnectAsync(string reason, CancellationToken ct)
    {
        _logger.LogInformation("Filter check {Checker}: LDAP connection lost ({Reason}); reconnecting", Name, reason);
        try { _reader?.Dispose(); } catch { /* already broken */ }
        _reader = null;
        LdapConnection reader;
        try
        {
            reader = await _connect!(ct);
        }
        catch
        {
            _reconnectFailed = true; // the server or the bind account is the problem, not the event
            throw;
        }
        _reader = reader;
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
            var results = await _reader!.SearchAsync(dn, LdapConnection.ScopeBase, group.LdapFilter, ["1.1"],
                false, _constraints, ct);

            // Read to the end so the search completes cleanly; a base search returns at most one entry.
            bool found = false;
            while (await results.HasMoreAsync(ct))
            {
                try { await results.NextAsync(ct); found = true; }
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
            _logger.LogWarning("[{Filter}] Cannot read {Dn} to check the filter (LDAP result {Code}: {Message}); reporting on scope alone",
                group.Name, dn, ex.ResultCode, ex.LdapErrorMessage ?? ex.Message);
            return FilterCheck.Unreadable;
        }
    }

    public void Dispose()
    {
        try { _reader?.Dispose(); } catch { /* ignore */ }
        _queue.Dispose();
    }
}