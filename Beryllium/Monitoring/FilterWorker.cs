using System.Collections.Concurrent;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;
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

/// <summary>
/// One filter's worker: a dedicated thread with its own queue, LDAP connection (for the filter check) and handler.
/// The event reader posts every event that falls in the filter's scope; the worker checks the LDAP filter,
/// builds the change and calls the handler, one event at a time and in event order. A slow handler or filter
/// check only delays its own filter. With a <see cref="EventSpool"/>, each event is saved before it is queued and
/// deleted once the handler has returned, so events not handled yet survive a restart or reconnect.
/// </summary>
internal sealed class FilterWorker : IDisposable
{
    private const string MatchAll = "(objectClass=*)";

    /// <summary>
    /// Sessions an event may end (by failing its filter check) before it is dropped, so one event cannot block its
    /// filter. Server-wide errors (connection lost, timeouts, server busy or unavailable, failing to reconnect) do not
    /// count: they say nothing about the event.
    /// </summary>
    internal const int MaxAttempts = 3;

    private readonly MonitoredSearch _filter;
    private readonly bool _matchAll;
    private readonly string _ldapFilter;
    private readonly LdapSearchConstraints _constraints;
    private readonly HashSet<string>? _monitored;
    private readonly string? _serviceAccount;
    private readonly IDirectoryChangeHandler _handler;
    private readonly Func<CancellationToken, Task<LdapConnection>>? _connect;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _session;
    private readonly Action? _onFault;
    private readonly EventSpool? _spool;
    private readonly BlockingCollection<PendingEvent> _queue = new();
    private readonly Thread _thread;
    private volatile LdapConnection? _reader;
    private volatile bool _started;
    private bool _spoolFailing;
    private bool _reconnectFailed;

    /// <param name="reader">Connection for the filter check (null: every change is taken as matching, for tests).</param>
    /// <param name="connect">Opens a new reader connection when the current one has dropped (idle timeout, firewall).</param>
    /// <param name="session">Cancelled to stop the worker; also cancelled on fault when <paramref name="onFault"/> is null.</param>
    /// <param name="checkTimeout">Longest a filter check may take, so a half-open connection cannot hang the worker.</param>
    /// <param name="spool">Keeps the filter's events on disk until handled (null: in memory only).</param>
    /// <param name="onFault">Called when the worker fails, so the monitor can end the stream without cancelling sibling workers.</param>
    /// <param name="lane">This worker's lane (0-based) when the filter has <paramref name="lanes"/> workers (see <see cref="FilterGroup"/>).</param>
    public FilterWorker(MonitoredSearch filter, IDirectoryChangeHandler handler, LdapConnection? reader,
        Func<CancellationToken, Task<LdapConnection>>? connect, ILogger logger, CancellationTokenSource session,
        TimeSpan? checkTimeout = null, EventSpool? spool = null, Action? onFault = null, int lane = 0, int lanes = 1)
    {
        Name = lanes > 1 ? $"{filter.Name} #{lane + 1}" : filter.Name;
        _spool = spool;
        _onFault = onFault;
        _filter = filter;
        _matchAll = string.IsNullOrWhiteSpace(filter.Filter) || filter.Filter.Trim().Equals(MatchAll, StringComparison.OrdinalIgnoreCase);
        _ldapFilter = _matchAll ? MatchAll : filter.Filter;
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
        _monitored = filter.Attributes.Count == 0 || filter.Attributes.Contains("*")
            ? null
            : new HashSet<string>(filter.Attributes, StringComparer.OrdinalIgnoreCase);
        _serviceAccount = filter.HasServiceAccount ? DN.Normalize(filter.ServiceAccountDn!) : null;
        _handler = handler;
        _reader = reader;
        _connect = connect;
        _logger = logger;
        _session = session;
        _thread = new Thread(Run) { IsBackground = true, Name = $"Filter {Name}" };
    }

    /// <summary>The filter's name, with the lane number (users #2) when the filter has more than one worker.</summary>
    public string Name { get; }

    public IDirectoryChangeHandler Handler => _handler;

    /// <summary>The error that stopped the worker (an LDAP connection problem in the filter check), if any.</summary>
    public Exception? Fault { get; private set; }

    /// <summary>True while the worker thread runs (started and not finished yet).</summary>
    public bool IsAlive => _started && _thread.IsAlive;

    /// <summary>Cheap checks done on the reader side: base DN and scope, change type and attribute.</summary>
    public bool Accepts(ClassifiedEvent change) =>
        (DN.IsInScope(change.Dn, _filter.BaseDn, _filter.Scope)
         || change.PreviousDn is not null && DN.IsInScope(change.PreviousDn, _filter.BaseDn, _filter.Scope))
        && _filter.ChangeTypes.HasFlag(ToFlag(change.ChangeType))
        && (change.Attribute is null || _monitored is null || _monitored.Contains(change.Attribute.Attribute));

    /// <summary>
    /// True when the change was made by this filter's service account (loopback prevention). The reader skips such
    /// events for this filter before they are queued or saved.
    /// </summary>
    public bool IsOwnChange(string? perpetrator) =>
        _serviceAccount is not null && !string.IsNullOrEmpty(perpetrator) && DN.Normalize(perpetrator) == _serviceAccount;

    /// <summary>Queues an event, saving it to the spool first. Runs on the event reader.</summary>
    public void Post(EdirEvent e, ClassifiedEvent change)
    {
        var pending = PendingEvent.From(e, change, DateTimeOffset.UtcNow);
        if (_spool is not null)
        {
            try
            {
                pending = _spool.Add(pending);
                if (_spoolFailing)
                {
                    _spoolFailing = false;
                    _logger.LogInformation("[{Filter}] Pending events are saved to {Path} again", _filter.Name, _spool.Path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still handled, but lost if the service stops first. Logged once until saving works again.
                if (!_spoolFailing)
                    _logger.LogError(ex, "[{Filter}] Cannot save events to {Path}; they are kept in memory only until saving works again",
                        _filter.Name, _spool.Path);
                _spoolFailing = true;
            }
        }
        _queue.TryAdd(pending);
    }

    /// <summary>
    /// Queues the events left in the spool by an earlier session or run, ahead of new ones. Call before
    /// <see cref="Start"/> and before any <see cref="Post"/>. Returns how many there were.
    /// </summary>
    public int RestorePending()
    {
        if (_spool is null)
            return 0;
        var pending = _spool.Load();
        RestorePending(pending);
        return pending.Count;
    }

    /// <summary>Queues events already loaded from the spool (by <see cref="FilterGroup"/>, which shares it between lanes).</summary>
    internal void RestorePending(IEnumerable<PendingEvent> events)
    {
        foreach (var e in events)
            _queue.TryAdd(e);
    }

    public int Pending => _queue.Count;

    public void Start()
    {
        _thread.Start();
        _started = true;
    }

    /// <summary>No more events; the worker finishes the queued ones and stops.</summary>
    public void Complete() => _queue.CompleteAdding();

    /// <summary>Waits for the thread to finish. True at once for a worker that was never started.</summary>
    public bool Join(TimeSpan timeout) => !_started || _thread.Join(timeout);

    /// <summary>Drops the reader connection, so a filter check blocked on a dead connection fails at once.</summary>
    public void Abort()
    {
        try { _reader?.Disconnect(); } catch { /* already broken */ }
    }

    private void Run()
    {
        var ct = _session.Token;
        PendingEvent? current = null;
        try
        {
            foreach (var e in _queue.GetConsumingEnumerable(ct))
            {
                current = e;
                ProcessAsync(e, ct).GetAwaiter().GetResult();
                // Not reached when the session is cancelled or the check fails: the event stays for the next worker.
                _spool?.Remove(e);
                current = null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Fault = ex;
            _logger.LogError(ex, "[{Filter}] Worker failed; ending the session", Name);
            // Only events on disk are counted (and can be dropped); a failed reconnect says nothing about the event.
            if (current is { Sequence: > 0 } && _spool is not null && !_reconnectFailed && CountsAgainstEvent(ex)
                && _spool.RecordFailure(current) >= MaxAttempts)
            {
                _logger.LogError("[{Filter}] Dropping {EventType} on {Dn} ({EventId}): it failed {Attempts} times",
                    _filter.Name, current.TypeName, current.Change.Dn, current.Timestamp, MaxAttempts);
                _spool.Remove(current);
            }
            if (_onFault is not null)
                _onFault();
            else
                try { _session.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task ProcessAsync(PendingEvent e, CancellationToken ct)
    {
        var change = e.Change;
        var check = change.ChangeType == DirectoryChangeType.Delete ? FilterCheck.Unreadable : await CheckFilterAsync(change, ct);
        if (!ShouldReport(change, check))
        {
            _logger.LogDebug("[{Filter}] {ChangeType} on {Dn} skipped: {Check} ({LdapFilter})",
                _filter.Name, change.ChangeType, change.Dn, check, _ldapFilter);
            return;
        }

        var detectedAt = e.ReceivedAt;
        var directoryChange = new DirectoryChangeEvent(
            _filter.Name, change.ChangeType, change.Dn, change.PreviousDn, detectedAt,
            change.Attribute is null ? [] : [change.Attribute])
        {
            EventType = e.TypeName,
            DeliveryId = e.DeliveryId,
            EventId = e.Timestamp?.ToString(),
            EventTime = e.Timestamp?.Time,
            ChangeTime = e.Timestamp is { } ts && EventClassifier.TimestampIsChangeTime(e.EventType) ? ts.Time : detectedAt,
            Perpetrator = e.Perpetrator,
            ObjectClass = e.ClassId,
            Syntax = e.Syntax,
            Replayed = e.Replayed,
        };

        try
        {
            await _handler.HandleAsync(directoryChange, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Includes a handler's own timeouts (TaskCanceledException): only the session's cancellation stops the worker.
            _logger.LogError(ex, "[{Filter}] {Handler} failed for {ChangeType} {Dn}",
                _filter.Name, _handler.GetType().Name, directoryChange.ChangeType, directoryChange.Dn);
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
    ];

    /// <summary>
    /// Whether a change is reported after the filter check. Entries that cannot be read are reported on scope alone.
    /// Value and other events on an entry that is gone are skipped: deleting an entry sends DeleteEntry followed by
    /// a DeleteValue for every value, and each would otherwise be reported. (Value events on the old DN of an entry
    /// renamed or moved since are skipped the same way; the rename or move itself is reported.)
    /// </summary>
    internal static bool ShouldReport(ClassifiedEvent change, FilterCheck check) => check switch
    {
        FilterCheck.NoMatch => false,
        FilterCheck.Gone => change.ChangeType is not (DirectoryChangeType.Modify or DirectoryChangeType.Other),
        _ => true,
    };

    /// <summary>
    /// LDAP result codes that concern one entry only (no rights, held on another server, ...). The filter
    /// cannot be checked then, so the event is reported on scope alone; any other error stops the worker.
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
    /// Result codes of a reader connection that has dropped (idle timeout, firewall, server restart). The worker
    /// opens a new connection and tries once more before it gives up and ends the session.
    /// </summary>
    internal static readonly HashSet<int> ConnectionErrors =
    [
        LdapException.ServerDown,
        LdapException.ConnectError,
        LdapException.LdapTimeout,
    ];

    private async Task<FilterCheck> CheckFilterAsync(ClassifiedEvent change, CancellationToken ct)
    {
        if (_reader is null)
            return FilterCheck.Match;

        // A filter that matches everything only needs to know whether a value event's entry still exists
        // (see ShouldReport); other changes are taken as they are.
        if (_matchAll && change.ChangeType is not (DirectoryChangeType.Modify or DirectoryChangeType.Other))
            return FilterCheck.Match;

        string dn = change.Dn;

        if (!_reader.Connected && _connect is not null)
            await ReconnectAsync("not connected", ct);

        try
        {
            return await SearchAsync(dn, ct);
        }
        catch (LdapException ex) when (ConnectionErrors.Contains(ex.ResultCode) && _connect is not null)
        {
            await ReconnectAsync($"LDAP result {ex.ResultCode}: {ex.LdapErrorMessage ?? ex.Message}", ct);
            return await SearchAsync(dn, ct); // a second failure stops the worker
        }
    }

    private async Task ReconnectAsync(string reason, CancellationToken ct)
    {
        _logger.LogInformation("[{Filter}] Reader connection lost ({Reason}); reconnecting", Name, reason);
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

    private async Task<FilterCheck> SearchAsync(string dn, CancellationToken ct)
    {
        try
        {
            var results = await _reader!.SearchAsync(dn, LdapConnection.ScopeBase, _ldapFilter, ["1.1"],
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
                _filter.Name, dn, ex.ResultCode, ex.LdapErrorMessage ?? ex.Message);
            return FilterCheck.Unreadable;
        }
    }

    private static ChangeTypes ToFlag(DirectoryChangeType type) => type switch
    {
        DirectoryChangeType.Add => ChangeTypes.Add,
        DirectoryChangeType.Delete => ChangeTypes.Delete,
        DirectoryChangeType.ModDn => ChangeTypes.ModDn,
        DirectoryChangeType.PasswordChange => ChangeTypes.PasswordChange,
        DirectoryChangeType.Other => ChangeTypes.Other,
        _ => ChangeTypes.Modify,
    };

    public void Dispose()
    {
        _queue.Dispose();
        _reader?.Dispose();
    }
}
