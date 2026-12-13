using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;
using Novell.Directory.Ldap;

namespace Beryllium.Monitoring;

/// <summary>
/// Reports eDirectory events as they arrive, one change per event. The only state is the queue of events not
/// handled yet, kept on disk (see below).
///
/// One event stream serves all filters. The reader maps each event to a change once
/// (<see cref="EventClassifier"/>) and posts it to the <see cref="FilterWorker"/> of every filter whose base DN,
/// scope, attributes and change types match. Each filter has its own worker threads (<see cref="FilterGroup"/>,
/// one by default) and handler, so filters are processed in parallel and a slow one does not hold up the others.
/// Within a filter, changes to one entry are handled one at a time in event order (with one worker, all changes
/// are); across filters there is no ordering.
///
/// With <see cref="BerylliumOptions.PersistPendingEvents"/>, every event a filter takes is saved to disk
/// (<see cref="EventSpool"/>) until its handler has run, so events that were queued when the service stopped or the
/// session ended are handled by the next worker, before new ones. eDirectory cannot replay events, though: changes
/// made while no stream is open (service stopped, connection lost) are not reported. Each reconnect logs the gap.
/// </summary>
public sealed class EventMonitor
{
    private static readonly TimeSpan WorkerStopTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WorkerCancelTimeout = TimeSpan.FromSeconds(10);

    private readonly BerylliumOptions _options;
    private readonly LdapConnectionFactory _connectionFactory;
    private readonly IFilterHandlerFactory _handlerFactory;
    private readonly ILogger _logger;
    private readonly HashSet<string> _ignored;
    private readonly HashSet<string> _passwordAttributes;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset? _gapStart;
    private readonly List<FilterWorker> _stuck = [];
    private bool _warnedAboutDnFormat;

    /// <summary>
    /// Completes when the first session is listening: the event subscription is active and every filter's
    /// worker is running, so any change made from now on is reported.
    /// </summary>
    public Task Ready => _ready.Task;

    internal Func<ChannelWriter<EdirEvent>, CancellationToken, Task<IAsyncDisposable>> StartStream { get; init; }

    internal Func<CancellationToken, Task<LdapConnection?>> ConnectReader { get; init; }

    internal TimeSpan StopTimeout { get; init; } = WorkerStopTimeout;

    internal TimeSpan CancelTimeout { get; init; } = WorkerCancelTimeout;

    public EventMonitor(
        BerylliumOptions options,
        LdapConnectionFactory connectionFactory,
        IFilterHandlerFactory handlerFactory,
        ILogger<EventMonitor> logger)
    {
        _options = options;
        _connectionFactory = connectionFactory;
        _handlerFactory = handlerFactory;
        _logger = logger;
        _ignored = new HashSet<string>(options.IgnoredAttributes, StringComparer.OrdinalIgnoreCase);
        _passwordAttributes = new HashSet<string>(options.EffectivePasswordAttributes, StringComparer.OrdinalIgnoreCase);
        StartStream = async (writer, ct) =>
        {
            var stream = new EdirEventStream(_options, _connectionFactory, _logger);
            try
            {
                await stream.StartAsync(writer, ct);
                return stream;
            }
            catch
            {
                await stream.DisposeAsync();
                throw;
            }
        };
        ConnectReader = async ct => await _connectionFactory.CreateBoundConnectionAsync(ct);
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var initialDelay = TimeSpan.FromSeconds(_options.ReconnectDelaySeconds);
        var maxDelay = TimeSpan.FromSeconds(_options.MaxReconnectDelaySeconds);
        var delay = initialDelay;

        Dictionary<string, EventSpool>? spools = null;
        var handlers = new List<(MonitoredSearch Filter, IDirectoryChangeHandler Handler, EventSpool? Spool)>();
        try
        {
            spools = OpenSpools();

            // One handler per filter for the lifetime of the monitor (it survives reconnects). Added one by one, so the
            // finally below disposes those already made if a later one fails.
            foreach (var filter in _options.Filters)
            {
                var handler = _handlerFactory.Create(filter);
                handlers.Add((filter, handler, spools?[filter.Name]));
                _logger.LogInformation("[{Filter}] Handled by {Handler}", filter.Name, handler.GetType().Name);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                var started = DateTimeOffset.UtcNow;
                try
                {
                    await RunSessionAsync(handlers, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "eDirectory event monitoring failed; reconnecting in {DelaySeconds} s", delay.TotalSeconds);
                }

                // A session that ran for a while counts as healthy: reset the back-off.
                if (DateTimeOffset.UtcNow - started > TimeSpan.FromMinutes(5))
                    delay = initialDelay;

                await Task.Delay(delay, stoppingToken);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, maxDelay.Ticks));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _ready.TrySetCanceled();
            foreach (var (filter, handler, _) in handlers)
            {
                if (_stuck.Any(w => w.IsAlive && ReferenceEquals(w.Handler, handler)))
                {
                    // Its worker is still inside the handler; disposing it now would pull resources from under it.
                    _logger.LogWarning("[{Filter}] Handler still running at shutdown; not disposed", filter.Name);
                    continue;
                }
                if (handler is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
                else (handler as IDisposable)?.Dispose();
            }
            foreach (var spool in spools?.Values ?? Enumerable.Empty<EventSpool>())
                spool.Dispose(); // releases the folder lock; a stuck worker can still delete its event file
            _logger.LogInformation("eDirectory event monitoring stopped");
        }
    }

    /// <summary>One spool per filter, or null when events are not persisted. Warns about folders of filters no longer configured.</summary>
    private Dictionary<string, EventSpool>? OpenSpools()
    {
        if (!_options.PersistPendingEvents)
            return null;

        string root = _options.EffectivePendingEventsDirectory;
        var shared = _options.Filters.GroupBy(f => EventSpool.FolderName(f.Name), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (shared is not null)
            throw new InvalidOperationException(
                $"Filters {string.Join(", ", shared.Select(f => $"\"{f.Name}\""))} would share the pending-events folder {shared.Key}; rename one.");

        EventSpool.CreateRoot(root);
        var spools = new Dictionary<string, EventSpool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var f in _options.Filters)
                spools[f.Name] = new EventSpool(Path.Combine(root, EventSpool.FolderName(f.Name)), _logger);
        }
        catch
        {
            foreach (var opened in spools.Values)
                opened.Dispose();
            throw;
        }
        _logger.LogInformation("Events not handled yet are kept in {Path}", root);

        var used = spools.Values.Select(s => Path.GetFileName(s.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Directory.EnumerateDirectories(root).Where(d => !used.Contains(Path.GetFileName(d))))
        {
            int left = Directory.EnumerateFiles(folder, "*.json").Count();
            if (left > 0)
                _logger.LogWarning("{Folder} holds {Count} events of a filter that is no longer configured; they are not handled",
                    folder, left);
        }
        return spools;
    }

    private async Task RunSessionAsync(List<(MonitoredSearch Filter, IDirectoryChangeHandler Handler, EventSpool? Spool)> handlers, CancellationToken ct)
    {
        await WaitForStuckWorkersAsync(ct);

        var channel = Channel.CreateUnbounded<EdirEvent>(new UnboundedChannelOptions { SingleReader = true });
        using var readerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var workerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workers = new List<FilterWorker>(); // every lane of every filter
        var groups = new List<FilterGroup>();
        IAsyncDisposable? stream = null;
        bool listening = false;
        try
        {
            stream = await StartStream(channel.Writer, ct);
            var streamOpenedAt = DateTimeOffset.UtcNow;

            foreach (var (filter, handler, spool) in handlers)
            {
                int laneCount = Math.Clamp(filter.Workers, 1, MonitoredSearch.MaxWorkers);
                var lanes = new List<FilterWorker>(laneCount);
                for (int lane = 0; lane < laneCount; lane++)
                {
                    // Each worker gets its own connection for the filter check, so workers never wait on each other.
                    var reader = await ConnectReader(ct);
                    var worker = new FilterWorker(filter, handler, reader,
                        reader is null ? null : async token => (await ConnectReader(token))!,
                        _logger, workerStop, TimeSpan.FromSeconds(Math.Max(10, _options.ConnectTimeoutSeconds)), spool,
                        onFault: () => { try { readerStop.Cancel(); } catch (ObjectDisposedException) { } },
                        lane, laneCount);
                    workers.Add(worker);
                    lanes.Add(worker);
                }
                var group = new FilterGroup(filter.Name, lanes, spool);
                groups.Add(group);
                // Events left by the last session or run go first; the stream is not read until all workers exist.
                int restored = group.RestorePending();
                if (restored > 0)
                    _logger.LogInformation("[{Filter}] Replaying {Count} events not handled before", filter.Name, restored);
            }
            foreach (var worker in workers)
                worker.Start();

            listening = true;
            if (_gapStart is { } gapStart)
                _logger.LogWarning(
                    "Event stream re-established. Changes made between {From:u} and {To:u} were not seen and will not be reported.",
                    gapStart, streamOpenedAt);
            _gapStart = null;
            _ready.TrySetResult();

            try
            {
                await foreach (var e in channel.Reader.ReadAllAsync(readerStop.Token))
                    Dispatch(e, groups);
                _logger.LogInformation("Event stream closed; re-establishing");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && workers.Any(w => w.Fault is not null))
            {
                // a worker failed and ended the session; its error is rethrown below
            }
        }
        finally
        {
            if (listening)
                _gapStart = DateTimeOffset.UtcNow;
            if (stream is not null)
                await stream.DisposeAsync();
            if (listening)
            {
                // Save and queue any events the stream had already read before closing.
                while (channel.Reader.TryRead(out var e))
                    Dispatch(e, groups);
            }
            StopWorkers(workers, workerStop);
        }

        if (workers.FirstOrDefault(w => w.Fault is not null)?.Fault is { } fault)
            ExceptionDispatchInfo.Throw(fault);
    }

    /// <summary>
    /// Lets the workers finish what is queued when a session ends, or cancels them at once when the service stops,
    /// then disposes them. One that still runs after cancellation (a handler ignoring its token) is kept, not disposed
    /// under its thread, and the next session waits for it, so a filter's handler is never called by two threads at once.
    /// </summary>
    private void StopWorkers(List<FilterWorker> workers, CancellationTokenSource workerStop)
    {
        foreach (var worker in workers)
            worker.Complete(); // on a session end, workers finish what is queued; on service stop, workerStop is already cancelled

        using var abortOnStop = workerStop.Token.Register(() =>
        {
            foreach (var worker in workers)
                worker.Abort(); // unblocks a filter check stuck on a dead connection
        });

        var late = new List<FilterWorker>();
        if (workerStop.IsCancellationRequested)
        {
            if (!_options.PersistPendingEvents)
                foreach (var worker in workers.Where(w => w.Pending > 0))
                    _logger.LogWarning("[{Filter}] Service stopping: {Pending} queued events are dropped (PersistPendingEvents is off)",
                        worker.Name, worker.Pending);
            late.AddRange(workers.Where(w => !w.Join(TimeSpan.Zero)));
        }
        else
        {
            // One deadline for all workers, so slow filters do not add up their timeouts.
            // A service stop during the wait ends it at once; the cancelled workers then get CancelTimeout below.
            var deadline = DateTimeOffset.UtcNow + StopTimeout;
            foreach (var worker in workers)
            {
                if (JoinUnlessCancelled(worker, deadline, workerStop.Token))
                    continue;
                if (!workerStop.IsCancellationRequested)
                    _logger.LogWarning("[{Filter}] Worker did not stop within {TimeoutSeconds} s ({Pending} events queued{Kept}); cancelling it",
                        worker.Name, StopTimeout.TotalSeconds, worker.Pending, _options.PersistPendingEvents ? ", kept for the next session" : "");
                late.Add(worker);
            }
        }

        if (late.Count > 0)
        {
            try { workerStop.Cancel(); } catch (ObjectDisposedException) { }
            var cancelDeadline = DateTimeOffset.UtcNow + CancelTimeout;
            foreach (var worker in late)
            {
                if (worker.Join(Remaining(cancelDeadline)))
                    continue;
                _logger.LogError("[{Filter}] Worker still running {TimeoutSeconds} s after cancellation; its handler ignores the cancellation token. " +
                                 "Monitoring resumes when it returns.", worker.Name, CancelTimeout.TotalSeconds);
                _stuck.Add(worker);
            }
        }

        foreach (var worker in workers)
            if (!_stuck.Contains(worker))
                worker.Dispose();
    }

    /// <summary>Joins the worker until the deadline, checking every 100 ms whether the service is stopping.</summary>
    private static bool JoinUnlessCancelled(FilterWorker worker, DateTimeOffset deadline, CancellationToken stop)
    {
        while (true)
        {
            var left = Remaining(deadline);
            if (worker.Join(left < TimeSpan.FromMilliseconds(100) ? left : TimeSpan.FromMilliseconds(100)))
                return true;
            if (stop.IsCancellationRequested || Remaining(deadline) == TimeSpan.Zero)
                return false;
        }
    }

    private static TimeSpan Remaining(DateTimeOffset deadline)
    {
        var left = deadline - DateTimeOffset.UtcNow;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>Before a new session: wait for workers of the last one that had not stopped, so handlers are never shared.</summary>
    private async Task WaitForStuckWorkersAsync(CancellationToken ct)
    {
        var lastLog = DateTimeOffset.MinValue;
        while (_stuck.Any(w => w.IsAlive))
        {
            if (DateTimeOffset.UtcNow - lastLog >= TimeSpan.FromMinutes(1))
            {
                lastLog = DateTimeOffset.UtcNow;
                _logger.LogWarning("Waiting for the handler of {Filters} to return before reconnecting",
                    string.Join(", ", _stuck.Where(w => w.IsAlive).Select(w => w.Name)));
            }
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        foreach (var worker in _stuck)
            worker.Dispose();
        _stuck.Clear();
    }

    /// <summary>Runs on the event reader: map the event once, hand it to every filter it concerns.</summary>
    private void Dispatch(EdirEvent e, List<FilterGroup> groups)
    {
        _logger.LogDebug("Event {Type} {Entry} attr={Attribute} newDn={NewDn} class={Class} by {Perpetrator}",
            e.TypeName, e.Entry, e.Attribute, e.NewDn, e.ClassId, e.Perpetrator);

        if (!_warnedAboutDnFormat && !string.IsNullOrEmpty(e.Entry) && !DN.LooksLikeLdapDn(e.Entry))
        {
            _warnedAboutDnFormat = true;
            _logger.LogWarning("eDirectory reported a name that is not an LDAP DN ({Entry}); base DN matching will not work for such events", e.Entry);
        }

        var change = EventClassifier.Classify(e, _passwordAttributes);
        if (change is null || change.Attribute is not null && _ignored.Contains(change.Attribute.Attribute))
            return;

        foreach (var group in groups)
        {
            if (!group.Accepts(change))
                continue;
            if (group.IsOwnChange(e.Perpetrator))
            {
                _logger.LogDebug("[{Filter}] {Type} on {Dn} skipped: made by the filter's own service account", group.Name, e.TypeName, change.Dn);
                continue;
            }
            group.Post(e, change);
        }
    }
}
