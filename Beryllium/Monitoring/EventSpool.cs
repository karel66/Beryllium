using System.Collections.Concurrent;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

using Beryllium.Ldap;

using Microsoft.Data.Sqlite;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// An event queued for one filter: what the worker needs to check the filter and build the change.
    /// Kept on disk by <see cref="EventSpool"/> until the handler is done with it. The raw value bytes are not kept.
    /// </summary>
    /// <param name="ReceivedAt">When the event reader received the event (reported as DetectedAt).</param>
    internal sealed record PendingEvent(
        int EventType,
        EdirTimestamp? Timestamp,
        string? Perpetrator,
        string? ClassId,
        string? Syntax,
        ClassifiedEvent Change,
        DateTimeOffset ReceivedAt)
    {
        /// <summary>
        /// Identifies this event for this filter, made when the event is queued and saved with it, so a replay after a
        /// restart or reconnect carries the same id. Unlike the eDirectory timestamp it is never shared by two events
        /// (DeleteValue, RenameEntry and MoveSourceEntry carry the timestamp of the value or entry, not of the change).
        /// </summary>
        public Guid DeliveryId { get; init; }

        /// <summary>
        /// The filter check passed: the event only waits for delivery. False for an event saved before it was checked
        /// (the service stopped first); it is checked when read back.
        /// </summary>
        public bool Checked { get; init; }

        /// <summary>
        /// The records the handler returned, saved before they are written back, so that a restart in the middle of the
        /// write-back finishes it without calling the handler again. Null until then, and for records that set a password
        /// attribute (password values are never written to disk).
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<SavedRecord>? Records { get; init; }

        /// <summary>
        /// How many of <see cref="Records"/> were done (applied, or failed for good) when the write-back last reported
        /// progress. Kept on disk in the progress table (<see cref="EventSpool.SaveProgress"/>), not in the event's row,
        /// unless the row is rewritten.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RecordsDone { get; init; }

        /// <summary>Position in the spool (its row number); 0 when the event is not on disk.</summary>
        [JsonIgnore]
        public long Sequence { get; init; }

        /// <summary>
        /// A DeleteValue on an entry the event reader saw deleted moments before (<see cref="DeleteTracker"/>): gone, so the
        /// filter check needs no search. Not saved: one read back from disk is searched, since the entry may exist again.
        /// </summary>
        [JsonIgnore]
        public bool AfterDelete { get; init; }

        /// <summary>Read back from disk: queued in an earlier run of the service.</summary>
        [JsonIgnore]
        public bool Replayed { get; init; }

        [JsonIgnore]
        public string TypeName => Enum.IsDefined(typeof(EdirEventType), this.EventType)
            ? ((EdirEventType)this.EventType).ToString()
            : $"Event{this.EventType}";

        public static PendingEvent From(EdirEvent e, ClassifiedEvent change, DateTimeOffset receivedAt) =>
            new(e.EventType, e.Timestamp, e.Perpetrator, e.ClassId, e.Syntax, change, receivedAt) { DeliveryId = Guid.NewGuid() };
    }

    /// <summary>
    /// One filter's events that its handler has not finished yet: its rows in the shared <see cref="SpoolStore"/>,
    /// read back in the order they were saved. An event is saved (committed to disk) before it is queued and removed after
    /// the handler returns, so events queued when the service stops, crashes or loses its connection are handled when the
    /// filter's next worker starts.
    ///
    /// Delivery is at least once: an event whose handler was running when the service stopped is handled again.
    /// </summary>
    internal sealed class EventSpool(SpoolStore store, string filter) : IDisposable
    {
        private readonly SpoolStore _store = store;
        private readonly bool _ownsStore;
        private readonly ConcurrentDictionary<long, int> _failures = new();

        /// <summary>A spool with a store of its own in <paramref name="directory"/> (one filter; for tests and tools).</summary>
        /// <exception cref="InvalidOperationException">The folder cannot be written, or another process has it open.</exception>
        public EventSpool(string directory, ILogger logger, string filter = "")
            : this(new SpoolStore(directory, logger), filter) => this._ownsStore = true;

        public void Dispose()
        {
            if (this._ownsStore)
            {
                this._store.Dispose();
            }
        }

        /// <summary>The filter whose events these are.</summary>
        public string Filter { get; } = filter;

        /// <summary>The database file.</summary>
        public string Path => this._store.DatabasePath;

        /// <summary>Events on disk.</summary>
        public int Count => this._store.Count(this.Filter);

        /// <summary>Saves an event and waits until it is on disk; returns it with its sequence number. Throws IOException on failure.</summary>
        public PendingEvent Add(PendingEvent e)
        {
            long sequence = this._store.Insert(this.Filter, SpoolStore.Serialize(e));
            return e with { Sequence = sequence };
        }

        /// <summary>
        /// Saves an event without waiting: <paramref name="saved"/> gets it with its sequence number once it is committed,
        /// <paramref name="failed"/> the error if it could not be. Both run on the writer thread, in the order the events
        /// were saved, and must not block.
        /// </summary>
        public void Add(PendingEvent e, Action<PendingEvent> saved, Action<Exception> failed) =>
            this._store.Insert(this.Filter, SpoolStore.Serialize(e), sequence => saved(e with { Sequence = sequence }), failed);

        /// <summary>Like <see cref="Update(PendingEvent)"/>, then calls <paramref name="saved"/> once committed (or failed).</summary>
        public void Update(PendingEvent e, Action<PendingEvent> saved, Action<Exception> failed) =>
            this._store.Update(e.Sequence, SpoolStore.Serialize(e), () => saved(e), failed);

        /// <summary>
        /// Calls <paramref name="then"/> with <paramref name="e"/> on the writer thread once everything saved or updated
        /// before is committed (or failed), without writing anything, so it keeps its place among their callbacks.
        /// </summary>
        public void After(PendingEvent e, Action<PendingEvent> then) => this._store.After(() => then(e));

        /// <summary>Waits until everything saved, updated or removed so far is committed.</summary>
        public void Flush() => this._store.Flush();

        /// <summary>Rewrites an event already on disk, keeping its place, and waits until it is committed (throws what the commit threw).</summary>
        public Task UpdateAsync(PendingEvent e)
        {
            TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Update(e, _ => done.TrySetResult(), ex => done.TrySetException(ex));
            return done.Task;
        }

        /// <summary>Rewrites an event already on disk, keeping its place. Does not wait for the disk.</summary>
        public PendingEvent Update(PendingEvent e)
        {
            if (e.Sequence > 0)
            {
                this._store.Update(e.Sequence, SpoolStore.Serialize(e));
            }

            return e;
        }

        /// <summary>
        /// Notes that the first <paramref name="done"/> of the event's records are written back. Kept in a row of its own
        /// rather than in the event's, which holds all the records: rewriting it after each record would cost the square
        /// of their number. Does not wait for the disk.
        /// </summary>
        public void SaveProgress(PendingEvent e, int done)
        {
            if (e.Sequence > 0)
            {
                this._store.SaveProgress(e.Sequence, done);
            }
        }

        /// <summary>Forgets an event the handler is done with. Does not wait: if it never reaches the disk, the event is handled again.</summary>
        public void Remove(PendingEvent e)
        {
            if (e.Sequence <= 0)
            {
                return;
            }

            _ = this._failures.TryRemove(e.Sequence, out _);
            this._store.Delete(e.Sequence);
        }

        /// <summary>Moves an event that will not be handled to the poison_events table, with the reason.</summary>
        public void Poison(PendingEvent e, string reason)
        {
            if (e.Sequence <= 0)
            {
                return;
            }

            _ = this._failures.TryRemove(e.Sequence, out _);
            this._store.Poison(e.Sequence, reason);
        }

        /// <summary>Counts a session that an event ended (kept in memory only); returns the count so far.</summary>
        public int RecordFailure(PendingEvent e) => this._failures.AddOrUpdate(e.Sequence, 1, (_, n) => n + 1);

        /// <summary>
        /// The events on disk, oldest first. A row that cannot be read is moved to poison_events, with an error logged, so
        /// it is not retried on every start.
        /// </summary>
        public List<PendingEvent> Load()
        {
            List<PendingEvent> events = [];
            foreach ((long sequence, string body, int? done) in this._store.Load(this.Filter))
            {
                try
                {
                    PendingEvent e = JsonSerializer.Deserialize<PendingEvent>(body, SpoolStore.Json)
                            ?? throw new JsonException("The row holds null.");
                    if (e.Change is null)
                    {
                        throw new JsonException("The row holds no change.");
                    }

                    events.Add(e with { Sequence = sequence, Replayed = true, RecordsDone = done ?? e.RecordsDone });
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    this._store.Logger.LogError(ex, "[{Filter}] Pending event {Sequence} cannot be read; moved to poison_events", this.Filter, sequence);
                    this._store.Poison(sequence, $"Cannot be read: {ex.Message}");
                }
            }
            return events;
        }
    }

    /// <summary>
    /// The pending events of all filters, in one SQLite database (pending.db, WAL, full sync) in the pending-events folder.
    /// One writer thread does all database work: it takes whatever is queued and commits it in one transaction, so a burst
    /// of events costs one flush to disk rather than one per event. A save waits for its commit; removes and updates do not.
    ///
    /// The folder is locked while the store is open, so a second Beryllium process (a console run next to the service)
    /// cannot replay or delete this one's events. Events that will not be handled (unreadable, or dropped after repeated
    /// failures) move to the poison_events table.
    /// </summary>
    internal sealed class SpoolStore : IDisposable
    {
        public const string DatabaseName = "pending.db";
        private const string LockFile = ".lock";

        /// <summary>Most operations committed in one transaction.</summary>
        private const int MaxBatch = 1000;

        internal static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

        private readonly FileStream _lock;
        private readonly SqliteConnection _db;
        private readonly BlockingCollection<Op> _ops = [];
        private readonly Thread _writer;

        /// <exception cref="InvalidOperationException">The folder cannot be written, or another process has it open.</exception>
        public SpoolStore(string directory, ILogger logger)
        {
            this.Directory = directory;
            this.Logger = logger;
            this.DatabasePath = System.IO.Path.Combine(directory, DatabaseName);
            try
            {
                _ = System.IO.Directory.CreateDirectory(directory);
                this._lock = new FileStream(System.IO.Path.Combine(directory, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw NotWritable(directory, System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(directory))!, ex);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException(
                    $"Pending-events folder '{directory}' is in use by another Beryllium process (or can't be written). " +
                    $"Stop the other one, or give this one its own Beryllium:PendingEventsDirectory. {ex.Message}", ex);
            }

            try
            {
                this._db = Open(this.DatabasePath);
                Execute(this._db, """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = FULL;
                CREATE TABLE IF NOT EXISTS events (
                    seq    INTEGER PRIMARY KEY AUTOINCREMENT,
                    filter TEXT NOT NULL,
                    body   TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS events_filter ON events (filter, seq);
                CREATE TABLE IF NOT EXISTS progress (
                    seq    INTEGER PRIMARY KEY,
                    done   INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS poison_events (
                    id     INTEGER PRIMARY KEY AUTOINCREMENT,
                    seq    INTEGER NOT NULL,
                    filter TEXT NOT NULL,
                    body   TEXT NOT NULL,
                    reason TEXT NOT NULL,
                    at     TEXT NOT NULL);
                """);
            }
            catch (SqliteException ex)
            {
                this._db?.Dispose();
                this._lock.Dispose(); // releases the folder for the next attempt
                throw new InvalidOperationException(
                    $"Pending-events database '{this.DatabasePath}' cannot be opened (SQLite error {ex.SqliteErrorCode}: {ex.Message}). " +
                    "If it is damaged, stop the service, move it aside and start again; its events are then not handled.", ex);
            }

            this._writer = new Thread(Write) { IsBackground = true, Name = "Pending events" };
            this._writer.Start();
        }

        public string Directory { get; }

        public string DatabasePath { get; }

        internal ILogger Logger { get; }

        public EventSpool For(string filter) => new(this, filter);

        internal static string Serialize(PendingEvent e) => JsonSerializer.Serialize(e, Json);

        // ---- operations (all run on the writer thread) ----

        /// <summary>An operation for the writer thread, with what to call once its batch is committed or has failed.</summary>
        private abstract class Op
        {
            public abstract void Run(SqliteConnection db, SqliteTransaction tx);
            public abstract void Committed();
            public abstract void Failed(Exception ex);
        }

        /// <summary>
        /// Calls <c>committed</c> with the result, or <c>failed</c> with the error (a SQLite error as an IOException
        /// naming the database), on the writer thread. A callback that throws is logged and never stops the writer.
        /// </summary>
        private sealed class Op<T>(SpoolStore store, Func<SqliteConnection, SqliteTransaction, T> run, Action<T> committed, Action<Exception> failed) : Op
        {
            private T _result = default!;

            public override void Run(SqliteConnection db, SqliteTransaction tx) => this._result = run(db, tx);

            public override void Committed() => Call(() => committed(this._result));

            public override void Failed(Exception ex) => Call(() => failed(ex is SqliteException sql
                ? new IOException($"Cannot write the pending-events database {store.DatabasePath} (SQLite error {sql.SqliteErrorCode}: {sql.Message}).", sql)
                : ex));

            private void Call(Action callback)
            {
                try { callback(); }
                catch (Exception ex) { store.Logger.LogError(ex, "A pending-events callback failed"); }
            }
        }

        /// <summary>
        /// Queues an operation; <paramref name="committed"/> or <paramref name="failed"/> is called on the writer thread
        /// once its batch is committed or has failed. When the store is closed, <paramref name="failed"/> is called at once,
        /// unless <paramref name="closedIsFailure"/> is false.
        /// </summary>
        private void Then<T>(Func<SqliteConnection, SqliteTransaction, T> run, Action<T> committed, Action<Exception> failed,
            bool closedIsFailure = true)
        {
            try
            {
                this._ops.Add(new Op<T>(this, run, committed, failed));
            }
            catch (InvalidOperationException ex) when (closedIsFailure) // completed or disposed: the store is closed
            {
                failed(new IOException($"The pending-events database {this.DatabasePath} is closed.", ex));
            }
            catch (InvalidOperationException)
            {
            }
        }

        /// <summary>Queues an operation and waits for its commit; throws what failed (IOException when the store is closed).</summary>
        private T Wait<T>(Func<SqliteConnection, SqliteTransaction, T> run)
        {
            TaskCompletionSource<T> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Then(run, r => done.TrySetResult(r), ex => done.TrySetException(ex));
            return done.Task.GetAwaiter().GetResult();
        }

        /// <summary>
        /// Queues an operation nobody waits for; a failure is logged as failing to <paramref name="what"/>. A closed store
        /// is ignored: the event stays on disk as it was and is handled again.
        /// </summary>
        private void Enqueue(Action<SqliteConnection, SqliteTransaction> run, string what) =>
            Then((db, tx) =>
            {
                run(db, tx);
                return true;
            }, static _ => { }, ex => this.Logger.LogError(ex, "Cannot {What} in the pending-events database; the event may be handled again", what),
                closedIsFailure: false);

        internal long Insert(string filter, string body) => Wait((db, tx) => InsertRow(db, tx, filter, body));

        internal void Insert(string filter, string body, Action<long> committed, Action<Exception> failed) =>
            Then((db, tx) => InsertRow(db, tx, filter, body), committed, failed);

        /// <summary>
        /// Rewrites an event's row. With <paramref name="failed"/>, calls back like <see cref="Insert(string, string, Action{long}, Action{Exception})"/>;
        /// without, nobody waits and a failure is logged.
        /// </summary>
        internal void Update(long sequence, string body, Action? committed = null, Action<Exception>? failed = null)
        {
            // The body has the event's RecordsDone: a progress row noted before is replaced by it.
            void Write(SqliteConnection db, SqliteTransaction tx)
            {
                Run(db, tx, "UPDATE events SET body = $b WHERE seq = $s", ("$b", body), ("$s", sequence));
                Run(db, tx, "DELETE FROM progress WHERE seq = $s", ("$s", sequence));
            }
            if (failed is null)
            {
                Enqueue(Write, "update an event");
                return;
            }

            Then((db, tx) =>
            {
                Write(db, tx);
                return true;
            }, _ => committed?.Invoke(), failed);
        }

        internal void After(Action then) => Then(static (_, _) => true, _ => then(), _ => then());

        internal void Flush()
        {
            try { _ = Wait(static (_, _) => true); }
            catch (IOException) { /* closed: nothing more will be committed */ }
        }

        private static long InsertRow(SqliteConnection db, SqliteTransaction tx, string filter, string body)
        {
            using SqliteCommand cmd = Command(db, tx, "INSERT INTO events (filter, body) VALUES ($f, $b) RETURNING seq", ("$f", filter), ("$b", body));
            return (long)cmd.ExecuteScalar()!;
        }

        internal void SaveProgress(long sequence, int done) =>
            Enqueue((db, tx) => Run(db, tx, "INSERT OR REPLACE INTO progress (seq, done) VALUES ($s, $d)", ("$s", sequence), ("$d", done)),
                "note write-back progress");

        internal void Delete(long sequence) =>
            Enqueue((db, tx) =>
            {
                Run(db, tx, "DELETE FROM events WHERE seq = $s", ("$s", sequence));
                Run(db, tx, "DELETE FROM progress WHERE seq = $s", ("$s", sequence));
            }, "remove a handled event");

        internal void Poison(long sequence, string reason) =>
            Enqueue((db, tx) =>
            {
                Run(db, tx, """
                INSERT INTO poison_events (seq, filter, body, reason, at)
                SELECT seq, filter, body, $r, $t FROM events WHERE seq = $s
                """, ("$s", sequence), ("$r", reason), ("$t", DateTimeOffset.UtcNow.ToString("O")));
                Run(db, tx, "DELETE FROM events WHERE seq = $s", ("$s", sequence));
                Run(db, tx, "DELETE FROM progress WHERE seq = $s", ("$s", sequence));
            }, "set aside an event");

        /// <summary>A filter's events, oldest first. Waits for every earlier write, so it sees them.</summary>
        internal List<(long Sequence, string Body, int? Done)> Load(string filter) => Wait((db, tx) =>
        {
            using SqliteCommand cmd = Command(db, tx, """
                SELECT e.seq, e.body, p.done FROM events e LEFT JOIN progress p ON p.seq = e.seq
                WHERE e.filter = $f ORDER BY e.seq
                """, ("$f", filter));
            using SqliteDataReader reader = cmd.ExecuteReader();
            List<(long, string, int?)> rows = [];
            while (reader.Read())
            {
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2)));
            }

            return rows;
        });

        internal int Count(string filter) => Wait((db, tx) =>
        {
            using SqliteCommand cmd = Command(db, tx, "SELECT COUNT(*) FROM events WHERE filter = $f", ("$f", filter));
            return Convert.ToInt32(cmd.ExecuteScalar());
        });

        /// <summary>Events per filter (pending, poison), for every filter that has any.</summary>
        public Dictionary<string, (int Pending, int Poison)> Counts() => Wait((db, tx) => ReadCounts(db, tx));

        /// <summary>
        /// The counts of the database in <paramref name="directory"/>, read next to a running service (SQLite lets readers
        /// share it); null when there is no database. Opened read-only, so reading changes nothing: a read-write connection
        /// that is the last to close folds the WAL file into pending.db, which <c>--pending</c> must not do to a service's
        /// files (or to a folder its account cannot write). <paramref name="busyTimeout"/> is how long to wait for a lock
        /// (30 s by default; the metrics use a short one so collection is never held up).
        /// </summary>
        public static Dictionary<string, (int Pending, int Poison)>? CountsOf(string directory, TimeSpan? busyTimeout = null)
        {
            string path = System.IO.Path.Combine(directory, DatabaseName);
            if (!File.Exists(path))
            {
                return null;
            }

            using SqliteConnection db = Open(path, busyTimeout, SqliteOpenMode.ReadOnly);
            return ReadCounts(db, null);
        }

        private static Dictionary<string, (int Pending, int Poison)> ReadCounts(SqliteConnection db, SqliteTransaction? tx)
        {
            Dictionary<string, (int Pending, int Poison)> counts = new(StringComparer.Ordinal);
            foreach ((string table, bool poison) in new[] { ("events", false), ("poison_events", true) })
            {
                using SqliteCommand cmd = Command(db, tx, $"SELECT filter, COUNT(*) FROM {table} GROUP BY filter");
                using SqliteDataReader reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    (int pending, int poisoned) = counts.GetValueOrDefault(reader.GetString(0));
                    int n = reader.GetInt32(1);
                    counts[reader.GetString(0)] = poison ? (pending, n) : (n, poisoned);
                }
            }
            return counts;
        }

        private void Write()
        {
            List<Op> batch = new(MaxBatch);
            foreach (Op first in this._ops.GetConsumingEnumerable())
            {
                batch.Clear();
                batch.Add(first);
                while (batch.Count < MaxBatch && this._ops.TryTake(out Op? more))
                {
                    batch.Add(more);
                }

                Dictionary<Op, Exception> failed = [];
                try
                {
                    using SqliteTransaction tx = this._db.BeginTransaction();
                    foreach (Op op in batch)
                    {
                        try { op.Run(this._db, tx); }
                        catch (SqliteException ex) { failed[op] = ex; } // that statement only; the others still commit
                    }
                    tx.Commit();
                }
                catch (Exception ex)
                {
                    // The commit itself failed (disk full, I/O error): nothing in the batch is on disk.
                    foreach (Op op in batch)
                    {
                        op.Failed(ex);
                    }

                    continue;
                }
                foreach (Op op in batch)
                {
                    if (failed.TryGetValue(op, out Exception? ex))
                    {
                        op.Failed(ex);
                    }
                    else
                    {
                        op.Committed();
                    }
                }
            }
        }

        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this._disposed, 1) == 1)
            {
                return;
            }

            this._ops.CompleteAdding();
            this._writer.Join(); // commits what is queued
            try { Execute(this._db, "PRAGMA wal_checkpoint(TRUNCATE);"); }
            catch (SqliteException ex) { this.Logger.LogWarning(ex, "Cannot checkpoint {Path}", this.DatabasePath); }
            this._db.Dispose();
            this._ops.Dispose();
            this._lock.Dispose();
        }

        private static SqliteConnection Open(string path, TimeSpan? busyTimeout = null, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
        {
            int timeoutMs = (int)(busyTimeout ?? TimeSpan.FromSeconds(30)).TotalMilliseconds;
            SqliteConnection db = new(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = mode,
                Pooling = false, // the file is released on Dispose (the folder lock and tests rely on it)
                DefaultTimeout = Math.Max(1, timeoutMs / 1000),
            }.ToString());
            db.Open();
            Execute(db, $"PRAGMA busy_timeout = {timeoutMs};");
            return db;
        }

        private static void Execute(SqliteConnection db, string sql)
        {
            using SqliteCommand cmd = db.CreateCommand();
            cmd.CommandText = sql;
            _ = cmd.ExecuteNonQuery();
        }

        private static void Run(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
        {
            using SqliteCommand cmd = Command(db, tx, sql, parameters);
            _ = cmd.ExecuteNonQuery();
        }

        private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
        {
            SqliteCommand cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            foreach ((string name, object value) in parameters)
            {
                _ = cmd.Parameters.AddWithValue(name, value);
            }

            return cmd;
        }

        private static InvalidOperationException NotWritable(string directory, string grantOn, Exception ex) => new(
            $"Pending-events folder '{directory}' can't be written by this account. Give it modify rights, e.g. " +
            $"icacls.exe \"{grantOn}\" /grant \"NT SERVICE\\Beryllium:(OI)(CI)M\", " +
            $"or set Beryllium:PendingEventsDirectory. {ex.Message}", ex);

        /// <summary>
        /// Creates the folder readable only by SYSTEM, Administrators and the service account, since the database holds
        /// attribute values. A folder that already exists keeps its permissions.
        /// </summary>
        public static void CreateRoot(string root)
        {
            if (System.IO.Directory.Exists(root))
            {
                return;
            }

            if (!OperatingSystem.IsWindows())
            {
                _ = System.IO.Directory.CreateDirectory(root);
                return;
            }

            DirectorySecurity security = new();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            foreach (SecurityIdentifier sid in new[]
                     {
                         new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                         new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                         WindowsIdentity.GetCurrent().User!,
                     }.Distinct())
            {
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit,
                    PropagationFlags.None, AccessControlType.Allow));
            }
            string parent = System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(root))!;
            try
            {
                _ = System.IO.Directory.CreateDirectory(parent);
                new DirectoryInfo(root).Create(security);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw NotWritable(root, parent, ex);
            }
        }
    }
}