using System.Diagnostics;
using System.Net.Sockets;

using Beryllium.Diagnostics;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Options;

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

        /// <summary>Reads the root DSE, to see that an idle connection still works.</summary>
        Task PingAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// Bound LDAP connections per filter account (<see cref="MonitoredSearch.Account"/> with a password), keyed by the
    /// account's normalized DN, so write-back does not open, secure and bind a connection for every change. One pool
    /// serves the whole service (a singleton); filters with the same account share its connections.
    /// <list type="bullet">
    /// <item>An account has at most as many connections as its filters have workers, up to
    /// <see cref="LdapPoolOptions.MaxConnectionsPerAccount"/>; more callers wait for one to be free. Each caller has its
    /// connection to itself until it returns, so one event's records go over one connection, in order.</item>
    /// <item>Connections are opened when first needed. eDirectory, firewalls and load balancers drop idle connections
    /// without a word, so one idle longer than <see cref="LdapPoolOptions.ValidateAfterSeconds"/> is checked with a
    /// root DSE read before it is used, and one idle longer than <see cref="LdapPoolOptions.IdleTimeoutSeconds"/> is
    /// closed.</item>
    /// <item>A connection that fails with a connection error (server down, connect error, LDAP timeout, I/O error) is
    /// closed, and the work is run once more on a new connection; the work itself knows what it already did.</item>
    /// </list>
    /// </summary>
    public sealed class LdapConnectionPool : IDisposable
    {
        private readonly Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);
        private readonly Func<Credentials, CancellationToken, Task<IPooledLdapConnection>> _connect;
        private readonly TimeProvider _time;
        private readonly ILogger _logger;
        private readonly BerylliumMetrics? _metrics;
        private readonly TimeSpan _validateAfter;
        private readonly TimeSpan _idleTimeout;
        private readonly TimeSpan _pingTimeout;
        private readonly ITimer _reaper;
        private volatile bool _disposed;

        public LdapConnectionPool(IOptions<BerylliumOptions> options, LdapConnectionFactory factory, TimeProvider time,
            ILogger<LdapConnectionPool> logger, BerylliumMetrics? metrics = null)
            : this(options.Value, async (credentials, ct) => new NovellConnection(await factory.CreateBoundConnectionAsync(credentials, ct)),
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

            foreach (IGrouping<string, MonitoredSearch> filters in options.Filters.Where(static f => f.CanWriteBack)
                .GroupBy(static f => DN.Normalize(f.ServiceAccountDn!), StringComparer.Ordinal))
            {
                int size = Math.Clamp(filters.Max(static f => f.Workers), 1, options.Pool.MaxConnectionsPerAccount);
                this._accounts[filters.Key] = new Account(filters.First().ServiceAccountDn!, filters.First().Account!, size);
            }

            TimeSpan period = TimeSpan.FromTicks(Math.Clamp(this._idleTimeout.Ticks / 2, TimeSpan.TicksPerSecond, TimeSpan.TicksPerMinute));
            this._reaper = time.CreateTimer(static state => ((LdapConnectionPool)state!).CloseIdle(), this, period, period);
            metrics?.TrackPool(this);
        }

        /// <summary>Whether <paramref name="accountDn"/> is a filter account with a password, so the pool can bind as it.</summary>
        public bool HasAccount(string accountDn) => this._accounts.ContainsKey(DN.Normalize(accountDn));

        /// <summary>Most connections the account may have (tests).</summary>
        internal int SizeOf(string accountDn) => this._accounts[DN.Normalize(accountDn)].Size;

        /// <summary>
        /// Runs <paramref name="work"/> on a connection bound as <paramref name="accountDn"/>, waiting for one to be free.
        /// When it fails with a connection error, the connection is closed and the work runs once more on a new one; a
        /// second connection error, a failed connect or bind, and any other error go to the caller. A connection is kept
        /// after an LDAP error about the operation (no such object, ...), since it still works.
        /// </summary>
        /// <exception cref="InvalidOperationException">The account is not one the pool binds as.</exception>
        public async Task ExecuteAsync(string accountDn, Func<IPooledLdapConnection, CancellationToken, Task> work, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(this._disposed, this);
            if (!this._accounts.TryGetValue(DN.Normalize(accountDn), out Account? account))
            {
                throw new InvalidOperationException($"{accountDn} is not a filter account with a password.");
            }

            await account.Slots.WaitAsync(cancellationToken);
            try
            {
                for (int attempt = 1; ; attempt++)
                {
                    IPooledLdapConnection connection = await this.TakeAsync(account, cancellationToken);
                    try
                    {
                        await work(connection, cancellationToken);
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
                        // Broken, or stopped while a request was out: its state is unknown, so it is not used again.
                        this.Close(account, connection);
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

        /// <summary>Open connections per account, busy and idle (for the metrics).</summary>
        internal IReadOnlyList<(string Account, int Busy, int Idle)> Snapshot()
        {
            List<(string, int, int)> result = [];
            foreach (Account account in this._accounts.Values)
            {
                lock (account.Gate)
                {
                    result.Add((account.Dn, account.Open - account.Idle.Count, account.Idle.Count));
                }
            }
            return result;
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
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(this._pingTimeout);
                    await candidate.Connection.PingAsync(timeout.Token);
                    return candidate.Connection;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    this.Close(account, candidate.Connection);
                    this._metrics?.PoolReconnected(account.Dn, "stale");
                    this._logger.LogInformation("Idle LDAP connection of {Account} no longer works ({Error}); opening a new one",
                        account.Dn, Describe(ex));
                }
                catch
                {
                    this.Close(account, candidate.Connection);
                    throw;
                }
            }

            IPooledLdapConnection connection = await this._connect(account.Credentials, cancellationToken);
            lock (account.Gate)
            {
                account.Open++;
            }
            this._logger.LogDebug("Opened an LDAP connection for {Account}", account.Dn);
            return connection;
        }

        private void Return(Account account, IPooledLdapConnection connection)
        {
            if (this._disposed || !connection.Connected)
            {
                this.Close(account, connection);
                return;
            }
            lock (account.Gate)
            {
                account.Idle.Add((connection, this._time.GetTimestamp()));
            }
        }

        private void Close(Account account, IPooledLdapConnection connection)
        {
            lock (account.Gate)
            {
                account.Open--;
            }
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
            foreach (Account account in this._accounts.Values)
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
        }

        /// <summary>A Novell connection as the pool uses it.</summary>
        private sealed class NovellConnection(LdapConnection connection) : IPooledLdapConnection
        {
            public bool Connected => connection.Connected;

            public Task AddAsync(LdapEntry entry, CancellationToken cancellationToken) => connection.AddAsync(entry, cancellationToken);

            public Task DeleteAsync(string dn, CancellationToken cancellationToken) => connection.DeleteAsync(dn, cancellationToken);

            public Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken) =>
                connection.ModifyAsync(dn, modifications, cancellationToken);

            public Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken) =>
                newParent is null
                    ? connection.RenameAsync(dn, newRdn, deleteOldRdn, cancellationToken)
                    : connection.RenameAsync(dn, newRdn, newParent, deleteOldRdn, cancellationToken);

            public async Task<bool> ExistsAsync(string dn, CancellationToken cancellationToken)
            {
                try
                {
                    await connection.ReadAsync(dn, ["1.1"], cancellationToken);
                    return true;
                }
                catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchObject)
                {
                    return false;
                }
            }

            public Task PingAsync(CancellationToken cancellationToken) => connection.ReadAsync("", ["vendorVersion"], cancellationToken);

            public void Dispose() => connection.Dispose();
        }
    }
}