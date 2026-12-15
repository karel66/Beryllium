using System.Threading.Channels;

using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Monitoring;

/// <summary>
/// One of a filter's delivery workers: an async loop with its own queue, sharing the filter's handler. It gets
/// events that have passed the filter check (<see cref="FilterChecker"/>), builds the change and calls the handler, one
/// event at a time and in event order. It holds no LDAP connection, so a handler retrying for hours costs nothing on
/// the directory side. A slow handler only delays its own filter (with more workers, its own lane). With a
/// <see cref="EventSpool"/>, each event is saved before it is queued and deleted once the handler has returned, so
/// events not handled yet survive a restart or reconnect.
///
/// Unlike <see cref="FilterChecker"/> it needs no thread of its own: handlers are async all the way (HTTP), so a worker
/// waiting on a slow receiver holds no thread.
/// </summary>
internal sealed class FilterWorker : IDisposable
{
    private readonly MonitoredSearch _filter;
    private readonly HashSet<string>? _monitored;
    private readonly string? _serviceAccount;
    private readonly IDirectoryChangeHandler _handler;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _session;
    private readonly Action? _onFault;
    private readonly EventSpool? _spool;
    private readonly Channel<PendingEvent> _queue = Channel.CreateUnbounded<PendingEvent>(new UnboundedChannelOptions { SingleReader = true });
    private int _pending; // the single-reader channel cannot count its items
    private Task? _run;
    private volatile bool _spoolFailing; // set on the spool's writer thread

    /// <param name="session">Cancelled to stop the worker; also cancelled on fault when <paramref name="onFault"/> is null.</param>
    /// <param name="spool">Keeps the filter's events on disk until handled (null: in memory only).</param>
    /// <param name="onFault">Called when the worker fails, so the monitor can end the stream without cancelling sibling workers.</param>
    /// <param name="lane">This worker's lane (0-based) when the filter has <paramref name="lanes"/> workers (see <see cref="FilterGroup"/>).</param>
    public FilterWorker(MonitoredSearch filter, IDirectoryChangeHandler handler, ILogger logger, CancellationTokenSource session,
        EventSpool? spool = null, Action? onFault = null, int lane = 0, int lanes = 1)
    {
        Name = lanes > 1 ? $"{filter.Name} #{lane + 1}" : filter.Name;
        _spool = spool;
        _onFault = onFault;
        _filter = filter;
        _monitored = filter.Attributes.Count == 0 || filter.Attributes.Contains("*")
            ? null
            : new HashSet<string>(filter.Attributes, StringComparer.OrdinalIgnoreCase);
        _serviceAccount = filter.HasServiceAccount ? DN.Normalize(filter.ServiceAccountDn!) : null;
        _handler = handler;
        _logger = logger;
        _session = session;
    }

    /// <summary>The filter's name, with the lane number (users #2) when the filter has more than one worker.</summary>
    public string Name { get; }

    public IDirectoryChangeHandler Handler => _handler;

    /// <summary>The error that stopped the worker, if any (handler errors are logged and do not stop it).</summary>
    public Exception? Fault { get; private set; }

    /// <summary>Completes when the worker has stopped; completed at once for a worker that was never started. Never faults.</summary>
    public Task Completion => _run ?? Task.CompletedTask;

    /// <summary>True while the worker runs (started and not finished yet).</summary>
    public bool IsAlive => _run is { IsCompleted: false };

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

    /// <summary>Queues a change without a filter check (taken as matching), saving it first.</summary>
    public void Post(EdirEvent e, ClassifiedEvent change) => Post(PendingEvent.From(e, change, DateTimeOffset.UtcNow));

    /// <summary>
    /// Queues an event that passed the filter check once it is saved (as checked): a new event gets a row, one read
    /// back unchecked has its row marked checked. Runs on a filter checker and does not wait for the disk: the spool's
    /// writer queues the event when its batch is committed, so events keep their order and a burst costs one flush.
    /// </summary>
    public void Post(PendingEvent e)
    {
        if (_spool is null || e.Sequence > 0 && e.Checked)
        {
            Enqueue(e);
            return;
        }
        if (e.Sequence == 0)
        {
            _spool.Add(e with { Checked = true }, Saved, ex => NotSaved(e, ex));
        }
        else
        {
            _spool.Update(e with { Checked = true }, Saved, ex => NotSaved(e, ex));
        }
    }

    /// <summary>Waits until every event posted so far is saved and queued.</summary>
    private void FlushSaves() => _spool?.Flush();

    private void Saved(PendingEvent e)
    {
        if (_spoolFailing)
        {
            _spoolFailing = false;
            _logger.LogInformation("[{Filter}] Pending events are saved to {Path} again", _filter.Name, _spool!.Path);
        }
        Enqueue(e);
    }

    private void NotSaved(PendingEvent e, Exception ex)
    {
        // Still handled, but lost if the service stops first (or checked again, if it was on disk). Logged once
        // until saving works again.
        if (!_spoolFailing)
        {
            _logger.LogError(ex, "[{Filter}] Cannot save events to {Path}; they are kept in memory only until saving works again",
                _filter.Name, _spool!.Path);
        }

        _spoolFailing = true;
        Enqueue(e);
    }

    private void Enqueue(PendingEvent e)
    {
        if (Write(e))
        {
            return;
        }
        // The worker is stopping (a check finished after the session's workers were told to finish).
        if (e.Sequence > 0)
        {
            _logger.LogDebug("[{Filter}] {Type} on {Dn} is kept on disk for the next session", Name, e.TypeName, e.Change.Dn);
        }
        else
        {
            _logger.LogWarning("[{Filter}] {Type} on {Dn} is dropped: the worker is stopping and it could not be saved", Name, e.TypeName, e.Change.Dn);
        }
    }

    /// <summary>
    /// Queues the events left in the spool by an earlier session or run, ahead of new ones, as they are (no filter
    /// check). Call before <see cref="Start"/> and before any <see cref="Post(PendingEvent)"/>. Returns how many there were.
    /// </summary>
    public int RestorePending()
    {
        if (_spool is null)
        {
            return 0;
        }

        var pending = _spool.Load();
        RestorePending(pending);
        return pending.Count;
    }

    /// <summary>Queues events already loaded from the spool (by <see cref="FilterGroup"/>, which shares it between lanes).</summary>
    internal void RestorePending(IEnumerable<PendingEvent> events)
    {
        foreach (var e in events)
        {
            Write(e);
        }
    }

    public int Pending => Volatile.Read(ref _pending);

    private bool Write(PendingEvent e)
    {
        Interlocked.Increment(ref _pending);
        if (_queue.Writer.TryWrite(e))
        {
            return true;
        }

        Interlocked.Decrement(ref _pending);
        return false;
    }

    public void Start() => _run = Task.Run(RunAsync);

    /// <summary>
    /// No more events; the worker finishes the queued ones and stops. Events posted before still waiting for their
    /// commit are queued first.
    /// </summary>
    public void Complete()
    {
        FlushSaves();
        _queue.Writer.TryComplete();
    }

    private async Task RunAsync()
    {
        var ct = _session.Token;
        try
        {
            await foreach (var e in _queue.Reader.ReadAllAsync(ct))
            {
                Interlocked.Decrement(ref _pending);
                await ProcessAsync(e, ct);
                // Not reached when the session is cancelled: the event stays for the next worker.
                _spool?.Remove(e);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Fault = ex;
            _logger.LogError(ex, "[{Filter}] Worker failed; ending the session", Name);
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

    private async Task ProcessAsync(PendingEvent e, CancellationToken ct)
    {
        var change = e.Change;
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

    private static ChangeTypes ToFlag(DirectoryChangeType type) => type switch
    {
        DirectoryChangeType.Add => ChangeTypes.Add,
        DirectoryChangeType.Delete => ChangeTypes.Delete,
        DirectoryChangeType.ModDn => ChangeTypes.ModDn,
        DirectoryChangeType.PasswordChange => ChangeTypes.PasswordChange,
        DirectoryChangeType.Other => ChangeTypes.Other,
        _ => ChangeTypes.Modify,
    };

    public void Dispose() => _queue.Writer.TryComplete();
}