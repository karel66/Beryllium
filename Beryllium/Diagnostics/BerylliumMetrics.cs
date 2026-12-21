using System.Diagnostics.Metrics;

namespace Beryllium.Diagnostics
{
    /// <summary>
    /// Beryllium's metrics (meter <c>Beryllium</c>), for dotnet-counters, dotnet-monitor or OpenTelemetry
    /// (<see cref="Options.MetricsOptions"/>), so the service can be watched without reading its log or running
    /// <c>--pending</c>. Tags: <c>filter</c> (the filter's name), <c>checker</c> (#1, #2, ...) and <c>outcome</c>.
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
    /// <item><c>beryllium.handler.duration</c> (s, per filter, outcome): one call of the filter's handler. Outcomes:
    /// <c>success</c>, <c>retry</c> (it threw <c>TransientHandlerException</c>), <c>failed</c> (any other exception).</item>
    /// <item><c>beryllium.handler.retries</c> (per filter): calls made again after a transient failure, counted when the
    /// wait ends.</item>
    /// <item><c>beryllium.handler.dropped</c> (per filter): events dropped because the handler failed with an exception that
    /// is not transient.</item>
    /// <item><c>beryllium.delivery.lag</c> (s, per filter): from the moment the service read the event to its delivery,
    /// including any time it spent pending across restarts.</item>
    /// <item><c>beryllium.ldap.pool.connections</c> (per <c>account</c> and <c>state</c>: <c>busy</c>, <c>idle</c>): open
    /// connections of the write-back pool (<see cref="IPoolGauge"/>).</item>
    /// <item><c>beryllium.ldap.pool.reconnects</c> (per account and <c>reason</c>: <c>connection-error</c>, <c>stale</c>):
    /// pooled connections found broken and replaced.</item>
    /// <item><c>beryllium.writeback.records</c> (per filter, <c>change_type</c> and outcome: <c>applied</c>, <c>failed</c>):
    /// records a handler returned.</item>
    /// <item><c>beryllium.writeback.refused</c> (per filter and <c>reason</c>: <c>no-password</c>):
    /// responses whose records were not applied at all.</item>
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
        private readonly Histogram<double> _handlerDuration;
        private readonly Counter<long> _retries;
        private readonly Counter<long> _dropped;
        private readonly Histogram<double> _lag;
        private readonly Counter<long> _poolReconnects;
        private readonly Counter<long> _writeBackRecords;
        private readonly Counter<long> _writeBackRefused;
        private volatile IPoolGauge? _pool;

        private volatile Session? _session;
        private volatile IReadOnlyList<IQueueGauge>? _filters;
        private volatile SpoolSource? _spool;
        private long _lastActivity; // TimeProvider timestamp of the last event read, or of the stream opening

        public BerylliumMetrics(IMeterFactory meterFactory, TimeProvider? time = null)
            : this(meterFactory.Create(MeterName), ownsMeter: false, time ?? TimeProvider.System)
        {
        }

        /// <summary>A meter of its own (tests, or use without dependency injection); disposed with this.</summary>
        /// <param name="time">Clock of the pending.db cache (tests).</param>
        internal BerylliumMetrics(TimeProvider? time = null) : this(new Meter(MeterName), ownsMeter: true, time ?? TimeProvider.System)
        {
        }

        private BerylliumMetrics(Meter meter, bool ownsMeter, TimeProvider time)
        {
            this._meter = meter;
            this._ownsMeter = ownsMeter;
            this._time = time;

            _ = this._meter.CreateObservableGauge("beryllium.stream.connected", () => this._session is { Connected: true } ? 1 : 0, "{stream}",
                "1 while an eDirectory event stream is open, 0 while reconnecting or stopped.");
            _ = this._meter.CreateObservableGauge("beryllium.stream.idle", ObserveIdle, "s",
                "Time since the last event was read (or since the stream opened), while a stream is open.");
            this._events = this._meter.CreateCounter<long>("beryllium.stream.events", "{event}", "eDirectory events read from the stream.");
            this._sessions = this._meter.CreateCounter<long>("beryllium.stream.sessions", "{session}", "Event streams opened (the first, then one per reconnect).");
            this._failures = this._meter.CreateCounter<long>("beryllium.stream.failures", "{session}", "Sessions that ended with an error; each is followed by a reconnect.");

            _ = this._meter.CreateObservableUpDownCounter("beryllium.check.queue.depth", ObserveCheckQueues, "{event}",
                "Events waiting for the filter check, per checker.");
            _ = this._meter.CreateObservableUpDownCounter("beryllium.delivery.queue.depth", ObserveDeliveryQueues, "{event}",
                "Events waiting in memory for delivery, per filter.");
            _ = this._meter.CreateObservableUpDownCounter("beryllium.spool.pending", () => ObserveSpool(poison: false), "{event}",
                "Events kept in pending.db until delivered, per filter.");
            _ = this._meter.CreateObservableUpDownCounter("beryllium.spool.poison", () => ObserveSpool(poison: true), "{event}",
                "Events set aside in the poison_events table of pending.db, per filter.");

            this._handlerDuration = this._meter.CreateHistogram("beryllium.handler.duration", "s",
                "Duration of one call of the filter's handler, per filter and outcome.", tags: null,
                advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets });
            this._retries = this._meter.CreateCounter<long>("beryllium.handler.retries", "{attempt}", "Handler calls made again after a transient failure.");
            this._dropped = this._meter.CreateCounter<long>("beryllium.handler.dropped", "{event}", "Events dropped because the handler failed for good.");
            this._lag = this._meter.CreateHistogram("beryllium.delivery.lag", "s",
                "Time from reading an event to delivering it, per filter.", tags: null,
                advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = LagBuckets });

            _ = this._meter.CreateObservableUpDownCounter("beryllium.ldap.pool.connections", ObservePool, "{connection}",
                "Open write-back LDAP connections, per account and state (busy, idle).");
            this._poolReconnects = this._meter.CreateCounter<long>("beryllium.ldap.pool.reconnects", "{connection}",
                "Pooled LDAP connections found broken and replaced, per account and reason.");
            this._writeBackRecords = this._meter.CreateCounter<long>("beryllium.writeback.records", "{record}",
                "Records from handlers, per filter, change type and outcome (applied, failed).");
            this._writeBackRefused = this._meter.CreateCounter<long>("beryllium.writeback.refused", "{response}",
                "Handler responses whose records were not applied at all, per filter and reason.");
        }

        /// <summary>The meter the instruments belong to (tests listen to this one only).</summary>
        internal Meter Meter => this._meter;

        /// <summary>A session's filter checkers, while they run.</summary>
        private sealed class Session(IReadOnlyList<IQueueGauge> checkers)
        {
            public IReadOnlyList<IQueueGauge> Checkers { get; } = checkers;
            public volatile bool Connected = true;
        }

        /// <summary>The pending-events database and the filters to report (0 when they have no rows).</summary>
        private sealed class SpoolSource(Func<Dictionary<string, (int Pending, int Poison)>?> readCounts, IReadOnlyList<string> filters)
        {
            public Func<Dictionary<string, (int Pending, int Poison)>?> ReadCounts { get; } = readCounts;
            public IReadOnlyList<string> Filters { get; } = filters;
            public readonly Lock Gate = new();
            public long LastReadTimestamp;
            public bool HasCachedCounts; // LastReadTimestamp is set: Counts holds the counts, or null when the read failed
            public Dictionary<string, (int Pending, int Poison)>? Counts;
        }

        // ---- Event stream ----

        /// <summary>A stream is open and its filter checkers run.</summary>
        internal void SessionStarted(IReadOnlyList<IQueueGauge> checkers)
        {
            Volatile.Write(ref this._lastActivity, this._time.GetTimestamp());
            this._session = new Session(checkers);
            this._sessions.Add(1);
        }

        /// <summary>The stream is closed; the session's queues are still being drained.</summary>
        internal void StreamClosed()
        {
            if (this._session is { } session)
            {
                session.Connected = false;
            }
        }

        /// <summary>The session's checkers have stopped.</summary>
        internal void SessionEnded() => this._session = null;

        internal void SessionFailed() => this._failures.Add(1);

        internal void EventRead()
        {
            Volatile.Write(ref this._lastActivity, this._time.GetTimestamp());
            this._events.Add(1);
        }

        private IEnumerable<Measurement<double>> ObserveIdle()
        {
            return this._session is not { Connected: true }
                ? []
                : [new Measurement<double>(this._time.GetElapsedTime(Volatile.Read(ref this._lastActivity)).TotalSeconds)];
        }

        private IEnumerable<Measurement<int>> ObserveCheckQueues()
        {
            if (this._session is not { } session)
            {
                return [];
            }

            List<Measurement<int>> measurements = new(session.Checkers.Count);
            foreach (IQueueGauge checker in session.Checkers)
            {
                try { measurements.Add(new Measurement<int>(checker.Pending, new KeyValuePair<string, object?>("checker", checker.Name))); }
                catch (ObjectDisposedException) { } // stopped and disposed while the session drains
            }
            return measurements;
        }

        /// <summary>The filters' delivery queues, reported from startup to shutdown: the workers keep running across reconnects.</summary>
        internal void TrackFilters(IReadOnlyList<IQueueGauge> filters) => this._filters = filters;

        internal void UntrackFilters() => this._filters = null;

        private IEnumerable<Measurement<int>> ObserveDeliveryQueues() =>
            this._filters is { } filters ? [.. filters.Select(f => new Measurement<int>(f.Pending, FilterTag(f.Name)))] : [];

        // ---- Pending-events database ----

        /// <summary>
        /// Reports the counts of pending.db for these filters (and any other it holds). <paramref name="readCounts"/> reads
        /// them (null: no database yet), waiting at most <see cref="SpoolBusyTimeout"/> for a busy database; it is called at
        /// most every <see cref="SpoolCacheTime"/>.
        /// </summary>
        internal void TrackSpool(Func<Dictionary<string, (int Pending, int Poison)>?> readCounts, IEnumerable<string> filters) =>
            this._spool = new SpoolSource(readCounts, [.. filters]);

        internal void UntrackSpool() => this._spool = null;

        private IEnumerable<Measurement<int>> ObserveSpool(bool poison)
        {
            if (this._spool is not { } spool)
            {
                return [];
            }

            Dictionary<string, (int Pending, int Poison)>? counts;
            lock (spool.Gate)
            {
                long now = this._time.GetTimestamp();
                if (!spool.HasCachedCounts || this._time.GetElapsedTime(spool.LastReadTimestamp, now) >= SpoolCacheTime)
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
                    spool.LastReadTimestamp = now;
                    spool.HasCachedCounts = true;
                }
                counts = spool.Counts;
            }
            return counts is null
                ? []
                : [.. spool.Filters.Concat(counts.Keys).Distinct(StringComparer.Ordinal).Select(f => new Measurement<int>(poison ? counts.GetValueOrDefault(f).Poison : counts.GetValueOrDefault(f).Pending, FilterTag(f)))];
        }

        // ---- Delivery to the handlers ----

        /// <summary>One call of a filter's handler ended.</summary>
        internal void HandlerEnded(string filterName, string outcome, TimeSpan duration) =>
            this._handlerDuration.Record(duration.TotalSeconds, FilterTag(filterName), new KeyValuePair<string, object?>("outcome", outcome));

        internal void Retrying(string filterName) => this._retries.Add(1, FilterTag(filterName));

        internal void Dropped(string filterName) => this._dropped.Add(1, FilterTag(filterName));

        /// <summary>An event was delivered; <paramref name="detectedAt"/> is when the service read it.</summary>
        internal void Delivered(string filterName, DateTimeOffset detectedAt) =>
            this._lag.Record(Math.Max(0, (this._time.GetUtcNow() - detectedAt).TotalSeconds), FilterTag(filterName));

        // ---- Write-back ----

        /// <summary>Reports the connections of <paramref name="pool"/>.</summary>
        internal void TrackPool(IPoolGauge pool) => this._pool = pool;

        private IEnumerable<Measurement<int>> ObservePool()
        {
            if (this._pool?.Snapshot() is not (string account, int busy, int idle))
            {
                return [];
            }

            return
            [
                new Measurement<int>(busy, new("account", account), new("state", "busy")),
                new Measurement<int>(idle, new("account", account), new("state", "idle")),
            ];
        }

        internal void PoolReconnected(string account, string reason) =>
            this._poolReconnects.Add(1, new KeyValuePair<string, object?>("account", account), new KeyValuePair<string, object?>("reason", reason));

        internal void WriteBackRecords(string filterName, string changeType, string outcome, int count = 1)
        {
            if (count > 0)
            {
                this._writeBackRecords.Add(count, FilterTag(filterName), new("change_type", changeType), new("outcome", outcome));
            }
        }

        internal void WriteBackRefused(string filterName, string reason) =>
            this._writeBackRefused.Add(1, FilterTag(filterName), new KeyValuePair<string, object?>("reason", reason));

        private static KeyValuePair<string, object?> FilterTag(string filterName) => new("filter", filterName);

        public void Dispose()
        {
            if (this._ownsMeter)
            {
                this._meter.Dispose();
            }
        }
    }
}