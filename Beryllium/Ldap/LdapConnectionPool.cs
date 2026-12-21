using System.Net.Sockets;
using System.Runtime.CompilerServices;

using Beryllium.Diagnostics;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Ldap
{
    /// <summary>
    /// Bound LDAP connections for the one account Beryllium writes as (<see cref="BerylliumOptions.WriterAccount"/>, with
    /// a password), so write-back does not open, secure and bind a connection for every change. One pool serves the
    /// whole service (a singleton), and all filters share its connections.
    /// <list type="bullet">
    /// <item>The pool has at most as many connections as all filters have workers together, up to
    /// <see cref="LdapPoolOptions.MaxConnections"/>; more callers wait for one to be free. Each caller has its
    /// connection to itself until it returns, so one event's records go over one connection, in order.</item>
    /// <item>Connections are opened when first needed. eDirectory, firewalls and load balancers drop idle connections
    /// without a word, so one idle longer than <see cref="LdapPoolOptions.ValidateAfterSeconds"/> is checked with a
    /// root DSE read before it is used, and one idle longer than <see cref="LdapPoolOptions.IdleTimeoutSeconds"/> is
    /// closed.</item>
    /// <item>A connection that fails with a connection error (server down, connect error, LDAP timeout, I/O error) is
    /// closed, and the work is run once more on a new connection; the work itself knows what it already did. An
    /// operation with no answer within <see cref="LdapPoolOptions.OperationTimeoutSeconds"/> counts as an LDAP
    /// timeout: the library sets no limit of its own on writes.</item>
    /// <item>Opening a connection (connect, TLS and bind) is limited to <see cref="BerylliumOptions.ConnectTimeoutSeconds"/>
    /// plus <see cref="LdapPoolOptions.OperationTimeoutSeconds"/>: the library limits only the TCP connect, so a server
    /// that stalls the TLS handshake or the bind would otherwise hold the caller's slot for good.</item>
    /// <item>A refused bind (invalid credentials) goes to the caller, and the account is not bound again for
    /// <see cref="LdapPoolOptions.BindPauseSeconds"/>: callers meanwhile get the same error without a bind, so a wrong
    /// password does not turn into a stream of failed binds that locks the account. Until a bind has worked (at
    /// startup, and after a refusal), callers bind one at a time, so the first wave of write-backs tries a wrong password
    /// once, not once per worker.</item>
    /// </list>
    /// </summary>
    public sealed class LdapConnectionPool : IPoolGauge, IDisposable
    {
        private readonly string? _dn;
        private readonly Credentials? _credentials;
        private readonly int _maxSize;
        private readonly SemaphoreSlim _slots;
        private readonly Lock _gate = new();
        // Idle connections, oldest first, with the TimeProvider.GetTimestamp of their return.
        private readonly List<(IPooledLdapConnection Connection, long ReturnedAt)> _idle = [];
        // Lets one caller bind at a time while _bindWorked is false.
        private readonly SemaphoreSlim _firstBind = new(1, 1);
        private int _openCount; // connections open now, idle or in use
        private long? _bindRefusedAt; // TimeProvider.GetTimestamp of the last refused bind
        // Whether the last bind worked and a connection it opened is still open; until then, binds go one at a time.
        private bool _bindWorked;
        private readonly Func<Credentials, CancellationToken, Task<IPooledLdapConnection>> _connect;
        private readonly TimeProvider _time;
        private readonly ILogger _logger;
        private readonly BerylliumMetrics? _metrics;
        private readonly TimeSpan _validateAfter;
        private readonly TimeSpan _idleTimeout;
        private readonly TimeSpan _pingTimeout;
        private readonly TimeSpan _operationTimeout;
        private readonly TimeSpan _openTimeout;
        private readonly TimeSpan _bindPause;
        private readonly ConditionalWeakTable<IPooledLdapConnection, TimedConnection> _timed = [];
        private readonly ITimer _reaper;
        private volatile bool _disposed;

        public LdapConnectionPool(BerylliumOptions options, LdapConnectionFactory factory, TimeProvider time,
            ILogger<LdapConnectionPool> logger, BerylliumMetrics? metrics = null)
            : this(options, async (credentials, ct) => new NovellConnection(await factory.CreateBoundConnectionAsync(credentials, ct),
                    TimeSpan.FromSeconds(options.Pool.OperationTimeoutSeconds)),
                time, logger, metrics)
        {
        }

        internal LdapConnectionPool(BerylliumOptions options, Func<Credentials, CancellationToken, Task<IPooledLdapConnection>> connect,
            TimeProvider time, ILogger logger, BerylliumMetrics? metrics = null)
        {
            this._connect = connect;
            this._time = time;
            this._logger = logger;
            this._metrics = metrics;
            this._validateAfter = TimeSpan.FromSeconds(options.Pool.ValidateAfterSeconds);
            this._idleTimeout = TimeSpan.FromSeconds(options.Pool.IdleTimeoutSeconds);
            this._pingTimeout = TimeSpan.FromSeconds(Math.Max(1, options.ConnectTimeoutSeconds));
            this._operationTimeout = TimeSpan.FromSeconds(options.Pool.OperationTimeoutSeconds);
            this._openTimeout = this._pingTimeout + this._operationTimeout;
            this._bindPause = TimeSpan.FromSeconds(options.Pool.BindPauseSeconds);

            if (options.CanWriteBack)
            {
                this._dn = options.WriterDn!;
                this._credentials = options.WriterAccount!;
                // Every worker of every filter may be writing back at the same time.
                this._maxSize = Math.Clamp(options.Filters.Sum(static f => f.Workers), 1, options.Pool.MaxConnections);
            }
            this._slots = new SemaphoreSlim(Math.Max(1, this._maxSize), Math.Max(1, this._maxSize));

            TimeSpan period = TimeSpan.FromTicks(Math.Clamp(this._idleTimeout.Ticks / 2, TimeSpan.TicksPerSecond, TimeSpan.TicksPerMinute));
            this._reaper = time.CreateTimer(static state => ((LdapConnectionPool)state!).CloseIdle(), this, period, period);
            metrics?.TrackPool(this);
        }

        /// <summary>Whether a writer account with a password is set, so the pool can bind as it.</summary>
        public bool CanWrite => this._credentials is not null;

        /// <summary>The DN the pool binds as, or null when <see cref="CanWrite"/> is false.</summary>
        public string? AccountDn => this._dn;

        /// <summary>The pooled connection behind the one the work is handed (tests).</summary>
        internal static IPooledLdapConnection Unwrap(IPooledLdapConnection connection) =>
            connection is TimedConnection timed ? timed.Inner : connection;

        /// <summary>Most connections the pool may open (tests); 0 without a writer account.</summary>
        internal int MaxSize => this._maxSize;

        /// <summary>
        /// Runs <paramref name="work"/> on a connection bound as the writer account, waiting for one to be free.
        /// When it fails with a connection error, the connection is closed and the work runs once more on a new one; a
        /// second connection error, a failed connect or bind, and any other error go to the caller. A connection is kept
        /// after an LDAP error about the operation (no such object, ...), since it still works. Each operation the work
        /// runs is limited to <see cref="LdapPoolOptions.OperationTimeoutSeconds"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">No writer account with a password is set.</exception>
        public async Task ExecuteAsync(Func<IPooledLdapConnection, CancellationToken, Task> work, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(this._disposed, this);
            if (this._credentials is null)
            {
                throw new InvalidOperationException($"No {BerylliumOptions.SectionName}:WriterAccount with a Password is set.");
            }

            ThrowIfBindPaused();
            await this._slots.WaitAsync(cancellationToken);
            try
            {
                for (int attempt = 1; ; attempt++)
                {
                    ObjectDisposedException.ThrowIf(this._disposed, this);
                    ThrowIfBindPaused();
                    IPooledLdapConnection connection = await TakeAsync(cancellationToken);
                    try
                    {
                        TimedConnection timed = this._timed.GetValue(connection, c => new TimedConnection(c, this._operationTimeout, this._time));
                        await work(timed, cancellationToken);
                        Return(connection);
                        return;
                    }
                    catch (LdapException ex) when (!IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
                    {
                        Return(connection);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Broken, or stopped while a request was out: its state is unknown, so it is not used again. A
                        // request may still be under way on it, so the caller does not wait for it to close.
                        Close(connection, wait: false);
                        if (attempt > 1 || !IsConnectionError(ex) || cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        this._metrics?.PoolReconnected(this._dn!, "connection-error");
                        this._logger.LogWarning("LDAP connection of {Account} failed ({Error}); trying again on a new connection",
                            this._dn, Describe(ex));
                    }
                }
            }
            finally
            {
                _ = this._slots.Release();
            }
        }

        /// <summary>
        /// Errors of the connection rather than of the operation: the server or network dropped it (idle timeout,
        /// firewall, server restart) or it timed out.
        /// </summary>
        public static bool IsConnectionError(Exception ex) => ex switch
        {
            LdapException ldap => ldap.ResultCode is LdapException.ServerDown or LdapException.ConnectError or LdapException.LdapTimeout,
            IOException or SocketException or ObjectDisposedException => true,
            _ => false,
        };

        /// <summary>Open connections, busy and idle, with the account (for the metrics); null without one.</summary>
        public (string Account, int Busy, int Idle)? Snapshot()
        {
            if (this._dn is not { } dn)
            {
                return null;
            }
            lock (this._gate)
            {
                return (dn, this._openCount - this._idle.Count, this._idle.Count);
            }
        }

        /// <summary>A connection for one piece of work: an idle one that still works, or else a new one.</summary>
        private async Task<IPooledLdapConnection> TakeAsync(CancellationToken cancellationToken) =>
            await TryTakeValidIdleAsync(cancellationToken) ?? await OpenNewAsync(cancellationToken);

        /// <summary>
        /// The idle connection used last, checked with a read when it has been idle for a while; null when none is left.
        /// Those that expired or no longer work are closed on the way.
        /// </summary>
        private async Task<IPooledLdapConnection?> TryTakeValidIdleAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                (IPooledLdapConnection Connection, long ReturnedAt)? idle = null;
                lock (this._gate)
                {
                    if (this._idle.Count > 0)
                    {
                        idle = this._idle[^1];
                        this._idle.RemoveAt(this._idle.Count - 1);
                    }
                }
                if (idle is not { } candidate)
                {
                    return null;
                }

                TimeSpan unused = this._time.GetElapsedTime(candidate.ReturnedAt);
                if (unused >= this._idleTimeout || !candidate.Connection.Connected)
                {
                    Close(candidate.Connection);
                    continue;
                }
                if (unused < this._validateAfter)
                {
                    return candidate.Connection;
                }
                try
                {
                    await new TimedConnection(candidate.Connection, this._pingTimeout, this._time).PingAsync(cancellationToken);
                    return candidate.Connection;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    Close(candidate.Connection, wait: false);
                    this._metrics?.PoolReconnected(this._dn!, "stale");
                    this._logger.LogInformation("Idle LDAP connection of {Account} no longer works ({Error}); opening a new one",
                        this._dn, Describe(ex));
                }
                catch
                {
                    Close(candidate.Connection, wait: false);
                    throw;
                }
            }
        }

        /// <summary>Opens a connection, unless the account's bind is paused. A refused bind starts the pause.</summary>
        private async Task<IPooledLdapConnection> OpenNewAsync(CancellationToken cancellationToken)
        {
            // Until a bind has worked, one at a time: a wrong password then fails once and starts the pause, which the
            // callers waiting here see before they bind.
            bool oneAtATime = !Volatile.Read(ref this._bindWorked);
            if (oneAtATime)
            {
                await this._firstBind.WaitAsync(cancellationToken);
            }
            try
            {
                if (oneAtATime)
                {
                    ThrowIfBindPaused(); // outside BindNewAsync: a pause is not another refused bind and must not extend itself
                }
                IPooledLdapConnection connection = await BindNewAsync(cancellationToken);
                this._logger.LogDebug("Opened an LDAP connection for {Account}", this._dn);
                return connection;
            }
            finally
            {
                if (oneAtATime)
                {
                    _ = this._firstBind.Release();
                }
            }
        }

        /// <summary>Opens and counts a connection; when eDirectory refuses the bind, starts the account's bind pause.</summary>
        private async Task<IPooledLdapConnection> BindNewAsync(CancellationToken cancellationToken)
        {
            try
            {
                IPooledLdapConnection connection = await OpenAsync(cancellationToken);
                // Together, so a connection closing meanwhile (Close resets _bindWorked when _openCount reaches 0) cannot see
                // this one bound but not yet counted.
                lock (this._gate)
                {
                    this._openCount++;
                    Volatile.Write(ref this._bindWorked, true);
                }
                return connection;
            }
            catch (LdapException ex) when (ex.ResultCode == LdapException.InvalidCredentials)
            {
                Volatile.Write(ref this._bindWorked, false);
                if (this._bindPause > TimeSpan.Zero)
                {
                    lock (this._gate)
                    {
                        this._bindRefusedAt = this._time.GetTimestamp();
                    }
                    this._logger.LogError("eDirectory refused the bind as {Account} ({Error}); write-back does not bind as it again for {Pause}. " +
                        "Check the WriterAccount's Password and whether the account is locked or expired.", this._dn, Describe(ex), this._bindPause);
                }
                throw;
            }
        }

        /// <summary>
        /// Connects, secures and binds, within the open timeout. A connection that arrives after the caller gave up is
        /// closed, and a late failure is observed.
        /// </summary>
        private Task<IPooledLdapConnection> OpenAsync(CancellationToken cancellationToken) =>
            LdapWait.LimitAsync(ct => this._connect(this._credentials!, ct), this._openTimeout, this._time,
                $"No connection bound as {this._dn} within {this._openTimeout.TotalSeconds:0} s.",
                static late => late.ContinueWith(static t =>
                {
                    if (t.IsCompletedSuccessfully)
                    {
                        // Bound after the caller gave up: nobody else will close it.
                        try
                        {
                            t.Result.Dispose();
                        }
                        catch (Exception)
                        {
                        }
                    }
                }, TaskScheduler.Default),
                cancellationToken);

        /// <summary>Throws the refused bind again, without binding, while the account's bind pause lasts.</summary>
        private void ThrowIfBindPaused()
        {
            long? refusedAt;
            lock (this._gate)
            {
                refusedAt = this._bindRefusedAt;
            }
            if (refusedAt is { } at && this._time.GetElapsedTime(at) is TimeSpan since && since < this._bindPause)
            {
                // The text goes in the server message too: LdapException.Message gives only the result code's name.
                string why = $"The bind as {this._dn} was refused {since.TotalSeconds:0} s ago; not binding again for another " +
                    $"{(this._bindPause - since).TotalSeconds:0} s.";
                throw new LdapException(why, LdapException.InvalidCredentials, why);
            }
        }

        private void Return(IPooledLdapConnection connection)
        {
            bool keep;
            lock (this._gate)
            {
                // Checked under the lock Dispose's CloseIdle takes, so a connection returned while closing down is closed too.
                keep = !this._disposed && connection.Connected;
                if (keep)
                {
                    this._idle.Add((connection, this._time.GetTimestamp()));
                }
            }
            if (!keep)
            {
                Close(connection);
            }
        }

        /// <summary>
        /// Closes a connection of the pool. With <paramref name="wait"/> false it is closed on the thread pool: after a
        /// timeout or a stop the request may still hold the connection, and Novell's close can wait for it, which must not
        /// hold up the caller (a worker, or the service stopping).
        /// </summary>
        private void Close(IPooledLdapConnection connection, bool wait = true)
        {
            lock (this._gate)
            {
                this._openCount--;
                if (this._openCount == 0)
                {
                    // Nothing shows the password still works (it may have expired or changed while the pool was idle),
                    // so the next bind goes alone again.
                    Volatile.Write(ref this._bindWorked, false);
                }
            }
            if (wait)
            {
                Dispose(connection);
            }
            else
            {
                _ = Task.Run(() => Dispose(connection), CancellationToken.None);
            }
        }

        private void Dispose(IPooledLdapConnection connection)
        {
            try
            {
                connection.Dispose();
            }
            catch (Exception ex)
            {
                this._logger.LogDebug(ex, "Closing an LDAP connection of {Account} failed", this._dn);
            }
        }

        /// <summary>Closes connections idle longer than the idle timeout (the oldest are at the start of the list).</summary>
        internal void CloseIdle()
        {
            List<IPooledLdapConnection> expired = [];
            lock (this._gate)
            {
                while (this._idle.Count > 0
                    && (this._disposed || this._time.GetElapsedTime(this._idle[0].ReturnedAt) >= this._idleTimeout))
                {
                    expired.Add(this._idle[0].Connection);
                    this._idle.RemoveAt(0);
                }
            }
            foreach (IPooledLdapConnection connection in expired)
            {
                Close(connection);
            }
            if (expired.Count > 0 && !this._disposed)
            {
                this._logger.LogDebug("Closed {Count} idle LDAP connection(s) of {Account}", expired.Count, this._dn);
            }
        }

        private static string Describe(Exception ex) => ex is LdapException ldap ? $"{ldap.ResultCode} {ldap.Message}" : ex.Message;

        public void Dispose()
        {
            if (this._disposed)
            {
                return;
            }
            this._disposed = true;
            this._reaper.Dispose();
            CloseIdle();
        }

        /// <summary>
        /// Limits each operation to the operation timeout: an operation without an answer by then fails as an LDAP
        /// timeout, a connection error, so the pool closes the connection (abandoning the request) and the work can run
        /// on a new one. Whether eDirectory applied it is unknown, which the work handles as for a lost connection.
        /// </summary>
        private sealed class TimedConnection(IPooledLdapConnection inner, TimeSpan timeout, TimeProvider time) : IPooledLdapConnection
        {
            public IPooledLdapConnection Inner => inner;

            public bool Connected => inner.Connected;

            public Task AddAsync(LdapEntry entry, CancellationToken cancellationToken) =>
                LimitAsync(ct => inner.AddAsync(entry, ct), "add", cancellationToken);

            public Task DeleteAsync(string dn, CancellationToken cancellationToken) =>
                LimitAsync(ct => inner.DeleteAsync(dn, ct), "delete", cancellationToken);

            public Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken) =>
                LimitAsync(ct => inner.ModifyAsync(dn, modifications, ct), "modify", cancellationToken);

            public Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken) =>
                LimitAsync(ct => inner.RenameAsync(dn, newRdn, newParent, deleteOldRdn, ct), "rename", cancellationToken);

            public async Task<bool> HasValueAsync(string dn, string attribute, byte[] value, CancellationToken cancellationToken)
            {
                bool has = false;
                await LimitAsync(async ct => has = await inner.HasValueAsync(dn, attribute, value, ct), "compare", cancellationToken);
                return has;
            }

            public async Task<LdapEntry?> ReadAsync(string dn, string[] attributes, CancellationToken cancellationToken)
            {
                LdapEntry? entry = null;
                await LimitAsync(async ct => entry = await inner.ReadAsync(dn, attributes, ct), "read", cancellationToken);
                return entry;
            }

            public Task PingAsync(CancellationToken cancellationToken) => LimitAsync(inner.PingAsync, "read", cancellationToken);

            /// <summary>Not the pool's connection to close: the pool does that.</summary>
            public void Dispose()
            {
            }

            /// <summary>The pool closes the connection of a request given up on (see <see cref="LdapWait"/>).</summary>
            private Task LimitAsync(Func<CancellationToken, Task> operation, string name, CancellationToken cancellationToken) =>
                LdapWait.LimitAsync(operation, timeout, time, $"No answer to the LDAP {name} within {timeout.TotalSeconds:0} s.",
                    null, cancellationToken);
        }

        /// <summary>
        /// A Novell connection as the pool uses it. Every request carries a client time limit (the operation timeout), so
        /// a thread waiting in Novell for an answer that never comes is released even when nobody closes the connection;
        /// <see cref="TimedConnection"/> has already given up on it by then.
        /// </summary>
        private sealed class NovellConnection(LdapConnection connection, TimeSpan timeLimit) : IPooledLdapConnection
        {
            private readonly LdapConstraints _constraints = new() { TimeLimit = Milliseconds(timeLimit), ReferralFollowing = false };
            private readonly LdapSearchConstraints _search = new() { TimeLimit = Milliseconds(timeLimit), ReferralFollowing = false };

            public bool Connected => connection.Connected;

            public Task AddAsync(LdapEntry entry, CancellationToken cancellationToken) => connection.AddAsync(entry, this._constraints, cancellationToken);

            public Task DeleteAsync(string dn, CancellationToken cancellationToken) => connection.DeleteAsync(dn, this._constraints, cancellationToken);

            public Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken) =>
                connection.ModifyAsync(dn, modifications, this._constraints, cancellationToken);

            public Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken) =>
                newParent is null
                    ? connection.RenameAsync(dn, newRdn, deleteOldRdn, this._constraints, cancellationToken)
                    : connection.RenameAsync(dn, newRdn, newParent, deleteOldRdn, this._constraints, cancellationToken);

            public async Task<bool> HasValueAsync(string dn, string attribute, byte[] value, CancellationToken cancellationToken)
            {
                try
                {
                    return await connection.CompareAsync(dn, new LdapAttribute(attribute, value), this._constraints, cancellationToken);
                }
                catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchAttribute)
                {
                    return false;
                }
            }

            public async Task<LdapEntry?> ReadAsync(string dn, string[] attributes, CancellationToken cancellationToken)
            {
                try
                {
                    return await connection.ReadAsync(dn, attributes, this._search, cancellationToken);
                }
                catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchObject)
                {
                    return null;
                }
            }

            public Task PingAsync(CancellationToken cancellationToken) => connection.ReadAsync("", ["vendorVersion"], this._search, cancellationToken);

            public void Dispose() => connection.Dispose();

            private static int Milliseconds(TimeSpan limit) => (int)Math.Min(int.MaxValue, limit.TotalMilliseconds);
        }
    }
}