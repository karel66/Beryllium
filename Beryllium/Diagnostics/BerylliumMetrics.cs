using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Beryllium.Diagnostics;

/// <summary>
/// Beryllium's metrics (meter <c>Beryllium</c>), for dotnet-counters, dotnet-monitor or OpenTelemetry
/// (<see cref="Options.MetricsOptions"/>), so the service can be watched without reading its log or running
/// <c>--pending</c>. Tags: <c>filter</c> (the filter's name), <c>checker</c> (#1, #2, ...), <c>outcome</c> and
/// <c>http.response.status_code</c>.
/// <list type="bullet">
/// <item><c>beryllium.stream.connected</c>: 1 while an event stream is open, 0 otherwise (reconnecting, stopped).</item>
/// <item><c>beryllium.stream.idle</c> (s): time since the last event was read, or since the stream opened; only
/// while connected.</item>
/// <item><c>beryllium.stream.events</c>: events read from eDirectory.</item>
/// <item><c>beryllium.stream.sessions</c> / <c>beryllium.stream.failures</c>: streams opened, and sessions that
/// ended with an error (each is followed by a reconnect).</item>
/// <item><c>beryllium.check.queue.depth</c> (per checker): events waiting for the filter check.</item>
/// <item><c>beryllium.delivery.queue.depth</c> (per filter): events waiting for delivery in memory.</item>
/// <item><c>beryllium.spool.pending</c> / <c>beryllium.spool.poison</c> (per filter): rows in pending.db, the same
/// numbers as <c>--pending</c>; read at most every <see cref="SpoolCacheTime"/>.</item>
/// <item><c>beryllium.rest.request.duration</c> (s, per filter, outcome, status): one POST attempt. Outcomes:
/// <c>success</c>, <c>retry</c> (408, 429, 5xx), <c>refused</c> (other statuses), <c>timeout</c>, <c>error</c>
/// (no connection).</item>
/// <item><c>beryllium.rest.retries</c> (per filter): attempts made again after a failure, counted when the wait ends.</item>
/// <item><c>beryllium.rest.dropped</c> (per filter, status): events dropped because the receiver refused them.</item>
/// <item><c>beryllium.delivery.lag</c> (s, per filter): from the moment the service read the event to its delivery,
/// including any time it spent pending across restarts.</item>
/// <item><c>beryllium.ldap.pool.connections</c> (per <c>account</c> and <c>state</c>: <c>busy</c>, <c>idle</c>): open
/// connections of the write-back pool (<see cref="IPoolGauge"/>).</item>
/// <item><c>beryllium.ldap.pool.reconnects</c> (per account and <c>reason</c>: <c>connection-error</c>, <c>stale</c>):
/// pooled connections found broken and replaced.</item>
/// <item><c>beryllium.writeback.records</c> (per filter, <c>change_type</c> and outcome: <c>applied</c>, <c>failed</c>):
/// LDIF records a receiver answered with.</item>
/// <item><c>beryllium.writeback.refused</c> (per filter and <c>reason</c>: <c>unsigned</c>, <c>invalid-signature</c>,
/// <c>content-type</c>, <c>too-large</c>, <c>invalid-ldif</c>, <c>no-password</c>): answers whose records were not
/// applied at all.</item>
/// </list>
/// </summary>
public sealed class BerylliumMetrics : IDisposable
{
    public const string MeterName = "Beryllium";

    /// <summary>
    /// How long the pending.db counts (or a failure to read them) are reused before the database is read again.
    /// </summary>
    internal static readonly TimeSpan SpoolCacheTime = TimeSpan.FromSeconds(5);

    /// <summary>Longest wait for a lock on pending.db while collecting, so a busy database never holds up the other metrics.</summary>
    internal static readonly TimeSpan SpoolBusyTimeout = TimeSpan.FromSeconds(1);

    private static readonly double[] DurationBuckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60];
    private static readonly double[] LagBuckets = [0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300, 900, 3600, 14400, 86400];

    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly TimeProvider _time;
    private readonly Counter<long> _events;
    private readonly Counter<long> _sessions;
    private readonly Counter<long> _failures;
    private readonly Histogram<double> _requestDuration;
    private readonly Counter<long> _retries;
    private readonly Counter<long> _dropped;
    private readonly Histogram<double> _lag;
    private readonly Counter<long> _poolReconnects;
    private readonly Counter<long> _writeBackRecords;
    private readonly Counter<long> _writeBackRefused;
    private volatile IPoolGauge? _pool;

    private volatile Session? _session;
    private volatile SpoolSource? _spool;
    private long _lastActivity; // Stopwatch timestamp of the last event read, or of the stream opening

    public BerylliumMetrics(IMeterFactory meterFactory) : this(meterFactory.Create(MeterName), ownsMeter: false, TimeProvider.System)
    {
    }

    /// <summary>A meter of its own (tests, or use without dependency injection); disposed with this.</summary>
    /// <param name="time">Clock of the pending.db cache (tests).</param>
    internal BerylliumMetrics(TimeProvider? time = null) : this(new Meter(MeterName), ownsMeter: true, time ?? TimeProvider.System)
    {
    }

    private BerylliumMetrics(Meter meter, bool ownsMeter, TimeProvider time)
    {
        _meter = meter;
        _ownsMeter = ownsMeter;
        _time = time;

        _meter.CreateObservableGauge("beryllium.stream.connected", () => _session is { Connected: true } ? 1 : 0, "{stream}",
            "1 while an eDirectory event stream is open, 0 while reconnecting or stopped.");
        _meter.CreateObservableGauge("beryllium.stream.idle", ObserveIdle, "s",
            "Time since the last event was read (or since the stream opened), while a stream is open.");
        _events = _meter.CreateCounter<long>("beryllium.stream.events", "{event}", "eDirectory events read from the stream.");
        _sessions = _meter.CreateCounter<long>("beryllium.stream.sessions", "{session}", "Event streams opened (the first, then one per reconnect).");
        _failures = _meter.CreateCounter<long>("beryllium.stream.failures", "{session}", "Sessions that ended with an error; each is followed by a reconnect.");

        _meter.CreateObservableUpDownCounter("beryllium.check.queue.depth", ObserveCheckQueues, "{event}",
            "Events waiting for the filter check, per checker.");
        _meter.CreateObservableUpDownCounter("beryllium.delivery.queue.depth", ObserveDeliveryQueues, "{event}",
            "Events waiting in memory for delivery, per filter.");
        _meter.CreateObservableUpDownCounter("beryllium.spool.pending", () => ObserveSpool(poison: false), "{event}",
            "Events kept in pending.db until delivered, per filter.");
        _meter.CreateObservableUpDownCounter("beryllium.spool.poison", () => ObserveSpool(poison: true), "{event}",
            "Events set aside in the poison_events table of pending.db, per filter.");

        _requestDuration = _meter.CreateHistogram("beryllium.rest.request.duration", "s",
            "Duration of one POST attempt, per filter and outcome.", tags: null,
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets });
        _retries = _meter.CreateCounter<long>("beryllium.rest.retries", "{attempt}", "POST attempts made again after a failed one.");
        _dropped = _meter.CreateCounter<long>("beryllium.rest.dropped", "{event}", "Events dropped because the receiver refused them.");
        _lag = _meter.CreateHistogram("beryllium.delivery.lag", "s",
            "Time from reading an event to delivering it, per filter.", tags: null,
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = LagBuckets });

        _meter.CreateObservableUpDownCounter("beryllium.ldap.pool.connections", ObservePool, "{connection}",
            "Open write-back LDAP connections, per account and state (busy, idle).");
        _poolReconnects = _meter.CreateCounter<long>("beryllium.ldap.pool.reconnects", "{connection}",
            "Pooled LDAP connections found broken and replaced, per account and reason.");
        _writeBackRecords = _meter.CreateCounter<long>("beryllium.writeback.records", "{record}",
            "LDIF records from receivers, per filter, change type and outcome (applied, failed).");
        _writeBackRefused = _meter.CreateCounter<long>("beryllium.writeback.refused", "{response}",
            "Receiver answers whose LDIF records were not applied at all, per filter and reason.");
    }

    /// <summary>The meter the instruments belong to (tests listen to this one only).</summary>
    internal Meter Meter => _meter;

    /// <summary>A session's stages: its checkers and filters, while they run.</summary>
    private sealed class Session(IReadOnlyList<IQueueGauge> checkers, IReadOnlyList<IQueueGauge> filters)
    {
        public IReadOnlyList<IQueueGauge> Checkers { get; } = checkers;
        public IReadOnlyList<IQueueGauge> Filters { get; } = filters;
        public volatile bool Connected = true;
    }

    /// <summary>The pending-events database and the filters to report (0 when they have no rows).</summary>
    private sealed class SpoolSource(Func<Dictionary<string, (int Pending, int Poison)>?> readCounts, IReadOnlyList<string> filters)
    {
        public Func<Dictionary<string, (int Pending, int Poison)>?> ReadCounts { get; } = readCounts;
        public IReadOnlyList<string> Filters { get; } = filters;
        public readonly Lock Gate = new();
        public long ReadAt;
        public bool Read; // ReadAt is set: Counts holds the counts, or null when the read failed
        public Dictionary<string, (int Pending, int Poison)>? Counts;
    }

    // ---- Event stream ----

    /// <summary>A stream is open and its checkers and filters' workers run.</summary>
    internal void SessionStarted(IReadOnlyList<IQueueGauge> checkers, IReadOnlyList<IQueueGauge> filters)
    {
        Volatile.Write(ref _lastActivity, Stopwatch.GetTimestamp());
        _session = new Session(checkers, filters);
        _sessions.Add(1);
    }

    /// <summary>The stream is closed; the session's queues are still being drained.</summary>
    internal void StreamClosed()
    {
        if (_session is { } session)
        {
            session.Connected = false;
        }
    }

    /// <summary>The session's checkers and workers have stopped.</summary>
    internal void SessionEnded() => _session = null;

    internal void SessionFailed() => _failures.Add(1);

    internal void EventRead()
    {
        Volatile.Write(ref _lastActivity, Stopwatch.GetTimestamp());
        _events.Add(1);
    }

    private IEnumerable<Measurement<double>> ObserveIdle()
    {
        if (_session is not { Connected: true })
        {
            return [];
        }

        return [new Measurement<double>(Stopwatch.GetElapsedTime(Volatile.Read(ref _lastActivity)).TotalSeconds)];
    }

    private IEnumerable<Measurement<int>> ObserveCheckQueues()
    {
        if (_session is not { } session)
        {
            return [];
        }

        var measurements = new List<Measurement<int>>(session.Checkers.Count);
        foreach (var checker in session.Checkers)
        {
            try { measurements.Add(new Measurement<int>(checker.Pending, new KeyValuePair<string, object?>("checker", checker.Name))); }
            catch (ObjectDisposedException) { } // stopped and disposed while the session drains
        }
        return measurements;
    }

    private IEnumerable<Measurement<int>> ObserveDeliveryQueues()
    {
        if (_session is not { } session)
        {
            return [];
        }

        return session.Filters.Select(f => new Measurement<int>(f.Pending, Filter(f.Name))).ToList();
    }

    // ---- Pending-events database ----

    /// <summary>
    /// Reports the counts of pending.db for these filters (and any other it holds). <paramref name="readCounts"/> reads
    /// them (null: no database yet), waiting at most <see cref="SpoolBusyTimeout"/> for a busy database; it is called at
    /// most every <see cref="SpoolCacheTime"/>.
    /// </summary>
    internal void TrackSpool(Func<Dictionary<string, (int Pending, int Poison)>?> readCounts, IEnumerable<string> filters) =>
        _spool = new SpoolSource(readCounts, [.. filters]);

    internal void UntrackSpool() => _spool = null;

    private IEnumerable<Measurement<int>> ObserveSpool(bool poison)
    {
        if (_spool is not { } spool)
        {
            return [];
        }

        Dictionary<string, (int Pending, int Poison)>? counts;
        lock (spool.Gate)
        {
            long now = _time.GetTimestamp();
            if (!spool.Read || _time.GetElapsedTime(spool.ReadAt, now) >= SpoolCacheTime)
            {
                try
                {
                    spool.Counts = spool.ReadCounts() ?? [];
                }
                catch (Exception)
                {
                    // Busy or unreadable just now (the service logs its own errors). Report nothing rather than stale
                    // or zero counts, so a gap shows in the data, and do not try again before the cache time.
                    spool.Counts = null;
                }
                spool.ReadAt = now;
                spool.Read = true;
            }
            counts = spool.Counts;
        }
        if (counts is null)
        {
            return [];
        }

        return spool.Filters.Concat(counts.Keys).Distinct(StringComparer.Ordinal)
            .Select(f => new Measurement<int>(poison ? counts.GetValueOrDefault(f).Poison : counts.GetValueOrDefault(f).Pending, Filter(f)))
            .ToList();
    }

    // ---- REST delivery ----

    /// <summary>One POST attempt ended. <paramref name="status"/> is null when there was no answer.</summary>
    internal void RequestEnded(string filter, string outcome, int? status, TimeSpan duration)
    {
        var tags = new TagList { { "filter", filter }, { "outcome", outcome } };
        if (status is { } code)
        {
            tags.Add("http.response.status_code", code);
        }

        _requestDuration.Record(duration.TotalSeconds, tags);
    }

    internal void Retrying(string filter) => _retries.Add(1, Filter(filter));

    internal void Dropped(string filter, int status) =>
        _dropped.Add(1, Filter(filter), new KeyValuePair<string, object?>("http.response.status_code", status));

    /// <summary>An event was delivered; <paramref name="detectedAt"/> is when the service read it.</summary>
    internal void Delivered(string filter, DateTimeOffset detectedAt) =>
        _lag.Record(Math.Max(0, (DateTimeOffset.UtcNow - detectedAt).TotalSeconds), Filter(filter));

    // ---- Write-back ----

    /// <summary>Reports the connections of <paramref name="pool"/>.</summary>
    internal void TrackPool(IPoolGauge pool) => _pool = pool;

    private IEnumerable<Measurement<int>> ObservePool()
    {
        if (_pool is not { } pool)
        {
            return [];
        }

        var measurements = new List<Measurement<int>>();
        foreach (var (account, busy, idle) in pool.Snapshot())
        {
            measurements.Add(new Measurement<int>(busy, new("account", account), new("state", "busy")));
            measurements.Add(new Measurement<int>(idle, new("account", account), new("state", "idle")));
        }
        return measurements;
    }

    internal void PoolReconnected(string account, string reason) =>
        _poolReconnects.Add(1, new KeyValuePair<string, object?>("account", account), new KeyValuePair<string, object?>("reason", reason));

    internal void WriteBackRecords(string filter, string changeType, string outcome, int count = 1)
    {
        if (count > 0)
        {
            _writeBackRecords.Add(count, Filter(filter), new("change_type", changeType), new("outcome", outcome));
        }
    }

    internal void WriteBackRefused(string filter, string reason) =>
        _writeBackRefused.Add(1, Filter(filter), new KeyValuePair<string, object?>("reason", reason));

    private static KeyValuePair<string, object?> Filter(string name) => new("filter", name);

    public void Dispose()
    {
        if (_ownsMeter)
        {
            _meter.Dispose();
        }
    }
}