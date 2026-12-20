using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

using Beryllium.Diagnostics;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Ldap
{
    /// <summary>The LDAP operations write-back needs, on one bound connection (an interface so tests can fake it).</summary>
    public interface IPooledLdapConnection : IDisposable
    {
        bool Connected { get; }

        Task AddAsync(LdapEntry entry, CancellationToken cancellationToken);

        Task DeleteAsync(string dn, CancellationToken cancellationToken);

        Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken);

        /// <summary>Renames <paramref name="dn"/>, and moves it under <paramref name="newParent"/> when that is not null.</summary>
        Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken);

        /// <summary>Whether the entry exists (a base read of no attributes).</summary>
        Task<bool> ExistsAsync(string dn, CancellationToken cancellationToken);

        /// <summary>
        /// Whether the attribute of the entry has the value, by an LDAP compare, so the server's matching rule decides (a
        /// name in another case is the same value for most attributes). False when the entry has no such attribute.
        /// </summary>
        Task<bool> HasValueAsync(string dn, string attribute, byte[] value, CancellationToken cancellationToken);

        /// <summary>How many values the attribute of the entry has; 0 when it has none.</summary>
        Task<int> CountValuesAsync(string dn, string attribute, CancellationToken cancellationToken);

        /// <summary>Reads the root DSE, to see that an idle connection still works.</summary>
        Task PingAsync(CancellationToken cancellationToken);
    }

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
        private readonly Account? _account;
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
                // Every worker of every filter may be writing back at the same time.
                int size = Math.Clamp(options.Filters.Sum(static f => f.Workers), 1, options.Pool.MaxConnections);
                this._account = new Account(options.WriterDn!, options.WriterAccount!, size);
            }

            TimeSpan period = TimeSpan.FromTicks(Math.Clamp(this._idleTimeout.Ticks / 2, TimeSpan.TicksPerSecond, TimeSpan.TicksPerMinute));
            this._reaper = time.CreateTimer(static state => ((LdapConnectionPool)state!).CloseIdle(), this, period, period);
            metrics?.TrackPool(this);
        }

        /// <summary>Whether a writer account with a password is set, so the pool can bind as it.</summary>
        public bool CanWrite => this._account is not null;

        /// <summary>The DN the pool binds as, or null when <see cref="CanWrite"/> is false.</summary>
        public string? AccountDn => this._account?.Dn;

        /// <summary>The pooled connection behind the one the work is handed (tests).</summary>
        internal static IPooledLdapConnection Unwrap(IPooledLdapConnection connection) =>
            connection is TimedConnection timed ? timed.Inner : connection;

        /// <summary>Most connections the pool may open (tests); 0 without a writer account.</summary>
        internal int Size => this._account?.Size ?? 0;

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
            Account account = this._account
                ?? throw new InvalidOperationException($"No {BerylliumOptions.SectionName}:WriterAccount with a Password is set.");

            this.ThrowIfBindPaused(account);
            await account.Slots.WaitAsync(cancellationToken);
            try
            {
                for (int attempt = 1; ; attempt++)
                {
                    ObjectDisposedException.ThrowIf(this._disposed, this);
                    this.ThrowIfBindPaused(account);
                    IPooledLdapConnection connection = await this.TakeAsync(account, cancellationToken);
                    try
                    {
                        TimedConnection timed = this._timed.GetValue(connection, c => new TimedConnection(c, this._operationTimeout, this._time));
                        await work(timed, cancellationToken);
                        this.Return(account, connection);
                        return;
                    }
                    catch (LdapException ex) when (!IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
                    {
                        this.Return(account, connection);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Broken, or stopped while a request was out: its state is unknown, so it is not used again. A
                        // request may still be under way on it, so the caller does not wait for it to close.
                        this.Close(account, connection, wait: false);
                        if (attempt > 1 || !IsConnectionError(ex) || cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        this._metrics?.PoolReconnected(account.Dn, "connection-error");
                        this._logger.LogWarning("LDAP connection of {Account} failed ({Error}); trying again on a new connection",
                            account.Dn, Describe(ex));
                    }
                }
            }
            finally
            {
                account.Slots.Release();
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

        /// <summary>Open connections, busy and idle, tagged with the account (for the metrics); empty without one.</summary>
        public IReadOnlyList<(string Account, int Busy, int Idle)> Snapshot()
        {
            if (this._account is not { } account)
            {
                return [];
            }
            lock (account.Gate)
            {
                return [(account.Dn, account.Open - account.Idle.Count, account.Idle.Count)];
            }
        }

        private async Task<IPooledLdapConnection> TakeAsync(Account account, CancellationToken cancellationToken)
        {
            while (true)
            {
                (IPooledLdapConnection Connection, long ReturnedAt)? idle = null;
                lock (account.Gate)
                {
                    if (account.Idle.Count > 0)
                    {
                        idle = account.Idle[^1];
                        account.Idle.RemoveAt(account.Idle.Count - 1);
                    }
                }
                if (idle is not { } candidate)
                {
                    break;
                }

                TimeSpan unused = this._time.GetElapsedTime(candidate.ReturnedAt);
                if (unused >= this._idleTimeout || !candidate.Connection.Connected)
                {
                    this.Close(account, candidate.Connection);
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
                    this.Close(account, candidate.Connection, wait: false);
                    this._metrics?.PoolReconnected(account.Dn, "stale");
                    this._logger.LogInformation("Idle LDAP connection of {Account} no longer works ({Error}); opening a new one",
                        account.Dn, Describe(ex));
                }
                catch
                {
                    this.Close(account, candidate.Connection, wait: false);
                    throw;
                }
            }

            // Until a bind has worked, one at a time: a wrong password then fails once and starts the pause, which the
            // callers waiting here see before they bind.
            bool oneAtATime = !Volatile.Read(ref account.BindWorked);
            if (oneAtATime)
            {
                await account.FirstBind.WaitAsync(cancellationToken);
            }
            IPooledLdapConnection connection;
            try
            {
                if (oneAtATime)
                {
                    this.ThrowIfBindPaused(account);
                }
                connection = await this.OpenAsync(account, cancellationToken);
                // Together, so a connection closing meanwhile (Close resets BindWorked when Open reaches 0) cannot see
                // this one bound but not yet counted.
                lock (account.Gate)
                {
                    account.Open++;
                    Volatile.Write(ref account.BindWorked, true);
                }
            }
            catch (LdapException ex) when (ex.ResultCode == LdapException.InvalidCredentials)
            {
                Volatile.Write(ref account.BindWorked, false);
                if (this._bindPause > TimeSpan.Zero && ex.LdapErrorMessage?.StartsWith(PausedPrefix, StringComparison.Ordinal) != true)
                {
                    lock (account.Gate)
                    {
                        account.BindRefusedAt = this._time.GetTimestamp();
                    }
                    this._logger.LogError("eDirectory refused the bind as {Account} ({Error}); write-back does not bind as it again for {Pause}. " +
                        "Check the WriterAccount's Password and whether the account is locked or expired.", account.Dn, Describe(ex), this._bindPause);
                }
                throw;
            }
            finally
            {
                if (oneAtATime)
                {
                    account.FirstBind.Release();
                }
            }
            this._logger.LogDebug("Opened an LDAP connection for {Account}", account.Dn);
            return connection;
        }

        /// <summary>
        /// Connects, secures and binds, within the open timeout. A connection that arrives after the caller gave up is
        /// closed, and a late failure is observed.
        /// </summary>
        private async Task<IPooledLdapConnection> OpenAsync(Account account, CancellationToken cancellationToken)
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<IPooledLdapConnection> pending = this._connect(account.Credentials, limit.Token);
            try
            {
                return await pending.WaitAsync(this._openTimeout, this._time, cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                await limit.CancelAsync();
                _ = pending.ContinueWith(static t =>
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
                    return t.Exception;
                }, TaskScheduler.Default);
                if (ex is TimeoutException)
                {
                    string why = $"No connection bound as {account.Dn} within {this._openTimeout.TotalSeconds:0} s.";
                    throw new LdapException(why, LdapException.LdapTimeout, why);
                }
                throw;
            }
        }

        /// <summary>Starts the server message of the error <see cref="ThrowIfBindPaused"/> throws.</summary>
        private const string PausedPrefix = "The bind as ";

        /// <summary>Throws the refused bind again, without binding, while the account's bind pause lasts.</summary>
        private void ThrowIfBindPaused(Account account)
        {
            long? refusedAt;
            lock (account.Gate)
            {
                refusedAt = account.BindRefusedAt;
            }
            if (refusedAt is { } at && this._time.GetElapsedTime(at) is TimeSpan since && since < this._bindPause)
            {
                // The text goes in the server message too: LdapException.Message gives only the result code's name.
                string why = $"{PausedPrefix}{account.Dn} was refused {since.TotalSeconds:0} s ago; not binding again for another " +
                    $"{(this._bindPause - since).TotalSeconds:0} s.";
                throw new LdapException(why, LdapException.InvalidCredentials, why);
            }
        }

        private void Return(Account account, IPooledLdapConnection connection)
        {
            bool keep;
            lock (account.Gate)
            {
                // Checked under the lock Dispose's CloseIdle takes, so a connection returned while closing down is closed too.
                keep = !this._disposed && connection.Connected;
                if (keep)
                {
                    account.Idle.Add((connection, this._time.GetTimestamp()));
                }
            }
            if (!keep)
            {
                this.Close(account, connection);
            }
        }

        /// <summary>
        /// Closes a connection of the pool. With <paramref name="wait"/> false it is closed on the thread pool: after a
        /// timeout or a stop the request may still hold the connection, and Novell's close can wait for it, which must not
        /// hold up the caller (a worker, or the service stopping).
        /// </summary>
        private void Close(Account account, IPooledLdapConnection connection, bool wait = true)
        {
            lock (account.Gate)
            {
                account.Open--;
                if (account.Open == 0)
                {
                    // Nothing shows the password still works (it may have expired or changed while the pool was idle),
                    // so the next bind goes alone again.
                    Volatile.Write(ref account.BindWorked, false);
                }
            }
            if (wait)
            {
                this.Dispose(account, connection);
            }
            else
            {
                _ = Task.Run(() => this.Dispose(account, connection), CancellationToken.None);
            }
        }

        private void Dispose(Account account, IPooledLdapConnection connection)
        {
            try
            {
                connection.Dispose();
            }
            catch (Exception ex)
            {
                this._logger.LogDebug(ex, "Closing an LDAP connection of {Account} failed", account.Dn);
            }
        }

        /// <summary>Closes connections idle longer than the idle timeout (the oldest are at the start of the list).</summary>
        internal void CloseIdle()
        {
            if (this._account is { } account)
            {
                List<IPooledLdapConnection> expired = [];
                lock (account.Gate)
                {
                    while (account.Idle.Count > 0
                        && (this._disposed || this._time.GetElapsedTime(account.Idle[0].ReturnedAt) >= this._idleTimeout))
                    {
                        expired.Add(account.Idle[0].Connection);
                        account.Idle.RemoveAt(0);
                    }
                }
                foreach (IPooledLdapConnection connection in expired)
                {
                    this.Close(account, connection);
                }
                if (expired.Count > 0 && !this._disposed)
                {
                    this._logger.LogDebug("Closed {Count} idle LDAP connection(s) of {Account}", expired.Count, account.Dn);
                }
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
            this.CloseIdle();
        }

        private sealed class Account(string dn, Credentials credentials, int size)
        {
            public string Dn { get; } = dn;

            public Credentials Credentials { get; } = credentials;

            public int Size { get; } = size;

            public SemaphoreSlim Slots { get; } = new(size, size);

            public Lock Gate { get; } = new();

            /// <summary>Idle connections, oldest first, with the <see cref="TimeProvider.GetTimestamp"/> of their return.</summary>
            public List<(IPooledLdapConnection Connection, long ReturnedAt)> Idle { get; } = [];

            /// <summary>Connections open now, idle or in use.</summary>
            public int Open { get; set; }

            /// <summary><see cref="TimeProvider.GetTimestamp"/> of the last refused bind, or null.</summary>
            public long? BindRefusedAt { get; set; }

            /// <summary>
            /// Whether the last bind worked and a connection it opened is still open; until then, binds go one at a time
            /// (<see cref="FirstBind"/>).
            /// </summary>
            public bool BindWorked;

            /// <summary>Lets one caller bind at a time while <see cref="BindWorked"/> is false.</summary>
            public SemaphoreSlim FirstBind { get; } = new(1, 1);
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
                this.LimitAsync(ct => inner.AddAsync(entry, ct), "add", cancellationToken);

            public Task DeleteAsync(string dn, CancellationToken cancellationToken) =>
                this.LimitAsync(ct => inner.DeleteAsync(dn, ct), "delete", cancellationToken);

            public Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken) =>
                this.LimitAsync(ct => inner.ModifyAsync(dn, modifications, ct), "modify", cancellationToken);

            public Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken) =>
                this.LimitAsync(ct => inner.RenameAsync(dn, newRdn, newParent, deleteOldRdn, ct), "rename", cancellationToken);

            public async Task<bool> ExistsAsync(string dn, CancellationToken cancellationToken)
            {
                bool exists = false;
                await this.LimitAsync(async ct => exists = await inner.ExistsAsync(dn, ct), "read", cancellationToken);
                return exists;
            }

            public async Task<bool> HasValueAsync(string dn, string attribute, byte[] value, CancellationToken cancellationToken)
            {
                bool has = false;
                await this.LimitAsync(async ct => has = await inner.HasValueAsync(dn, attribute, value, ct), "compare", cancellationToken);
                return has;
            }

            public async Task<int> CountValuesAsync(string dn, string attribute, CancellationToken cancellationToken)
            {
                int count = 0;
                await this.LimitAsync(async ct => count = await inner.CountValuesAsync(dn, attribute, ct), "read", cancellationToken);
                return count;
            }

            public Task PingAsync(CancellationToken cancellationToken) => this.LimitAsync(inner.PingAsync, "read", cancellationToken);

            /// <summary>Not the pool's connection to close: the pool does that.</summary>
            public void Dispose()
            {
            }

            private async Task LimitAsync(Func<CancellationToken, Task> operation, string name, CancellationToken cancellationToken)
            {
                using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                // Novell's request methods wait for the answer synchronously before they return a task, so the request
                // runs on the thread pool: only then can the timeout or a stop end the wait.
                Task pending = Task.Run(() => operation(limit.Token), CancellationToken.None);
                try
                {
                    // WaitAsync gives up even when the library does not honour the token on a pending request.
                    await pending.WaitAsync(timeout, time, cancellationToken);
                }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
                {
                    await limit.CancelAsync();
                    // Timed out or stopped, the request may still fail once the pool closes its connection: observe that.
                    _ = pending.ContinueWith(static t => t.Exception, TaskScheduler.Default);
                    if (ex is TimeoutException)
                    {
                        string why = $"No answer to the LDAP {name} within {timeout.TotalSeconds:0} s.";
                        throw new LdapException(why, LdapException.LdapTimeout, why);
                    }
                    throw;
                }
            }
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

            public async Task<bool> ExistsAsync(string dn, CancellationToken cancellationToken)
            {
                try
                {
                    await connection.ReadAsync(dn, ["1.1"], this._search, cancellationToken);
                    return true;
                }
                catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchObject)
                {
                    return false;
                }
            }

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

            public async Task<int> CountValuesAsync(string dn, string attribute, CancellationToken cancellationToken)
            {
                LdapEntry entry = await connection.ReadAsync(dn, [attribute], this._search, cancellationToken);
                return entry.GetAttributeSet().TryGetValue(attribute, out LdapAttribute? values) ? values.Size() : 0;
            }

            public Task PingAsync(CancellationToken cancellationToken) => connection.ReadAsync("", ["vendorVersion"], this._search, cancellationToken);

            public void Dispose() => connection.Dispose();

            private static int Milliseconds(TimeSpan limit) => (int)Math.Min(int.MaxValue, limit.TotalMilliseconds);
        }
    }
}