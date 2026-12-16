using Beryllium.Diagnostics;
using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    public class LdapConnectionPoolTests
    {
        private const string A1 = "cn=a1,ou=accounts,o=sys";

        private readonly FakeLdap _directory = new();
        private readonly FakeTimeProvider _time = new();

        private LdapConnectionPool Create(int workers = 2, int maxConnections = 8, BerylliumMetrics? metrics = null, params MonitoredSearch[] more)
        {
            BerylliumOptions options = new()
            {
                Pool = { MaxConnectionsPerAccount = maxConnections, ValidateAfterSeconds = 60, IdleTimeoutSeconds = 300 },
                Filters = [Filter("users", A1, "cms:pw", workers), .. more],
            };
            return new LdapConnectionPool(options, this._directory.ConnectAsync, this._time, NullLogger.Instance, metrics);
        }

        private static MonitoredSearch Filter(string name, string user, string? password, int workers = 1) => new()
        {
            Name = name,
            BaseDn = "o=org",
            Url = "https://idm.example/" + name,
            Workers = workers,
            Account = new Credentials { User = user, Password = password },
        };

        private static Task Noop(IPooledLdapConnection connection, CancellationToken ct) => Task.CompletedTask;

        [Fact]
        public async Task An_operation_without_an_answer_times_out_and_runs_again_on_a_new_connection()
        {
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using LdapConnectionPool pool = this.Create(metrics: metrics);
            int calls = 0;
            this._directory.Add("cn=x,o=org");
            this._directory.Hangs = _ => ++calls == 1;

            Task run = pool.ExecuteAsync(A1, static (c, ct) => c.DeleteAsync("cn=x,o=org", ct), TestContext.Current.CancellationToken);
            await this._directory.Hung.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(run.IsCompleted);
            this._time.Advance(TimeSpan.FromSeconds(29));
            Assert.False(run.IsCompleted);
            this._time.Advance(TimeSpan.FromSeconds(1));
            await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(2, this._directory.Connects);
            Assert.True(this._directory.Opened[0].Disposed); // the request is abandoned with its connection
            Assert.Equal(["delete cn=x,o=org"], this._directory.Applied);
            Assert.Equal(1, capture.Sum("beryllium.ldap.pool.reconnects", ("reason", "connection-error")));
        }

        [Fact]
        public async Task A_second_timeout_goes_to_the_caller_as_an_LDAP_timeout()
        {
            using LdapConnectionPool pool = this.Create();
            this._directory.Hangs = static _ => true;

            Task run = pool.ExecuteAsync(A1, static (c, ct) => c.DeleteAsync("cn=x,o=org", ct), TestContext.Current.CancellationToken);
            for (int i = 0; i < 2; i++)
            {
                await this.WaitForConnectsAsync(i + 1);
                await Task.Delay(50, TestContext.Current.CancellationToken); // let the operation start
                this._time.Advance(TimeSpan.FromSeconds(30));
            }

            LdapException ex = await Assert.ThrowsAsync<LdapException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Equal(LdapException.LdapTimeout, ex.ResultCode);
            Assert.True(LdapConnectionPool.IsConnectionError(ex));
            Assert.All(this._directory.Opened, static c => Assert.True(c.Disposed));
            Assert.Equal((A1, 0, 0), Assert.Single(pool.Snapshot()));
        }

        [Fact]
        public async Task After_a_refused_bind_the_account_is_not_bound_again_for_the_pause()
        {
            using LdapConnectionPool pool = this.Create();
            this._directory.ConnectError = FakeLdap.Error(LdapException.InvalidCredentials);

            LdapException first = await Assert.ThrowsAsync<LdapException>(() => pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken));
            this._time.Advance(TimeSpan.FromSeconds(299));
            LdapException paused = await Assert.ThrowsAsync<LdapException>(() => pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken));

            Assert.Equal(LdapException.InvalidCredentials, first.ResultCode);
            Assert.Equal(LdapException.InvalidCredentials, paused.ResultCode);
            Assert.Contains("not binding again for another 1 s", paused.LdapErrorMessage);
            Assert.Equal(1, this._directory.Connects);

            this._directory.ConnectError = null;
            this._time.Advance(TimeSpan.FromSeconds(1));
            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);
            Assert.Equal(2, this._directory.Connects);
        }

        private async Task WaitForConnectsAsync(int count)
        {
            for (int i = 0; i < 200 && this._directory.Connects < count; i++)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Assert.Equal(count, this._directory.Connects);
        }

        [Fact]
        public async Task One_connection_serves_an_account_call_after_call()
        {
            using LdapConnectionPool pool = this.Create();
            List<IPooledLdapConnection> used = [];

            for (int i = 0; i < 3; i++)
            {
                await pool.ExecuteAsync(A1, (c, _) => { used.Add(c); return Task.CompletedTask; }, TestContext.Current.CancellationToken);
            }

            Assert.Equal(1, this._directory.Connects);
            Assert.Single(used.Distinct());
            Assert.Equal((A1, 0, 1), Assert.Single(pool.Snapshot()));
        }

        [Fact]
        public void Accounts_are_keyed_by_normalized_DN_and_need_a_password()
        {
            using LdapConnectionPool pool = this.Create(workers: 3, maxConnections: 8, metrics: null,
                Filter("groups", "CN=A1 , ou=accounts,o=sys", "cms:pw", workers: 12),
                Filter("loopback-only", "cn=b,o=sys", password: null));

            Assert.True(pool.HasAccount("cn=A1,OU=accounts,o=sys"));
            Assert.Equal(8, pool.SizeOf(A1));
            Assert.False(pool.HasAccount("cn=b,o=sys"));
            Assert.Single(pool.Snapshot());
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                pool.ExecuteAsync("cn=b,o=sys", Noop, CancellationToken.None).GetAwaiter().GetResult());
            Assert.Contains("not a filter account with a password", ex.Message);
        }

        [Fact]
        public void An_account_gets_as_many_connections_as_its_filters_have_workers()
        {
            using LdapConnectionPool pool = this.Create(workers: 3);

            Assert.Equal(3, pool.SizeOf(A1));
        }

        [Fact]
        public async Task Callers_beyond_the_pool_size_wait_for_a_free_connection()
        {
            using LdapConnectionPool pool = this.Create(workers: 1);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource firstRunning = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool secondRan = false;

            Task first = pool.ExecuteAsync(A1, async (_, _) => { firstRunning.SetResult(); await release.Task; }, CancellationToken.None);
            await firstRunning.Task;
            Task second = pool.ExecuteAsync(A1, (_, _) => { secondRan = true; return Task.CompletedTask; }, CancellationToken.None);
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.False(secondRan);
            Assert.Equal((A1, 1, 0), Assert.Single(pool.Snapshot()));

            release.SetResult();
            await Task.WhenAll(first, second);

            Assert.True(secondRan);
            Assert.Equal(1, this._directory.Connects);
        }

        [Fact]
        public async Task A_connection_error_replaces_the_connection_and_runs_the_work_once_more()
        {
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using LdapConnectionPool pool = this.Create(metrics: metrics);
            int runs = 0;

            await pool.ExecuteAsync(A1, (_, _) => ++runs == 1 ? throw FakeLdap.Error(LdapException.ServerDown) : Task.CompletedTask,
                TestContext.Current.CancellationToken);

            Assert.Equal(2, runs);
            Assert.Equal(2, this._directory.Connects);
            Assert.True(this._directory.Opened[0].Disposed);
            Assert.False(this._directory.Opened[1].Disposed);
            Assert.Equal(1, capture.Sum("beryllium.ldap.pool.reconnects", ("account", A1), ("reason", "connection-error")));
        }

        [Theory]
        [InlineData(LdapException.ConnectError)]
        [InlineData(LdapException.LdapTimeout)]
        public async Task A_second_connection_error_goes_to_the_caller(int resultCode)
        {
            using LdapConnectionPool pool = this.Create();
            int runs = 0;

            LdapException ex = await Assert.ThrowsAsync<LdapException>(() => pool.ExecuteAsync(A1,
                (_, _) => { runs++; throw FakeLdap.Error(resultCode); }, TestContext.Current.CancellationToken));

            Assert.Equal(resultCode, ex.ResultCode);
            Assert.Equal(2, runs);
            Assert.All(this._directory.Opened, static c => Assert.True(c.Disposed));
            Assert.Equal((A1, 0, 0), Assert.Single(pool.Snapshot()));
        }

        [Fact]
        public async Task An_IO_error_counts_as_a_connection_error()
        {
            using LdapConnectionPool pool = this.Create();
            int runs = 0;

            await pool.ExecuteAsync(A1, (_, _) => ++runs == 1 ? throw new IOException("reset") : Task.CompletedTask,
                TestContext.Current.CancellationToken);

            Assert.Equal(2, runs);
        }

        [Fact]
        public async Task An_error_about_the_operation_keeps_the_connection()
        {
            using LdapConnectionPool pool = this.Create();

            await Assert.ThrowsAsync<LdapException>(() => pool.ExecuteAsync(A1,
                (_, _) => throw FakeLdap.Error(LdapException.NoSuchObject), TestContext.Current.CancellationToken));
            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);

            Assert.Equal(1, this._directory.Connects);
            Assert.False(this._directory.Opened[0].Disposed);
        }

        [Fact]
        public async Task A_connection_stopped_during_work_is_not_used_again()
        {
            using LdapConnectionPool pool = this.Create();
            using CancellationTokenSource stop = new();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pool.ExecuteAsync(A1, async (_, ct) =>
            {
                await stop.CancelAsync();
                ct.ThrowIfCancellationRequested();
            }, stop.Token));
            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);

            Assert.Equal(2, this._directory.Connects);
            Assert.True(this._directory.Opened[0].Disposed);
        }

        [Fact]
        public async Task A_failed_connect_goes_to_the_caller_and_frees_the_slot()
        {
            using LdapConnectionPool pool = this.Create(workers: 1);
            this._directory.ConnectError = FakeLdap.Error(LdapException.ConnectError);

            await Assert.ThrowsAsync<LdapException>(() => pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken));
            this._directory.ConnectError = null;
            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);

            Assert.Equal(2, this._directory.Connects);
            Assert.Single(this._directory.Opened);
        }

        [Fact]
        public async Task A_connection_idle_past_the_validation_time_is_checked_before_use()
        {
            using LdapConnectionPool pool = this.Create();
            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);

            this._time.Advance(TimeSpan.FromSeconds(59));
            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);
            Assert.Equal(0, this._directory.Opened[0].Pings);

            this._time.Advance(TimeSpan.FromSeconds(60));
            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);
            Assert.Equal(1, this._directory.Opened[0].Pings);
            Assert.Equal(1, this._directory.Connects);
        }

        [Fact]
        public async Task An_idle_connection_the_server_dropped_is_replaced()
        {
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using LdapConnectionPool pool = this.Create(metrics: metrics);
            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);
            this._directory.Opened[0].PingError = FakeLdap.Error(LdapException.ServerDown);

            this._time.Advance(TimeSpan.FromSeconds(61));
            IPooledLdapConnection? used = null;
            await pool.ExecuteAsync(A1, (c, _) => { used = c; return Task.CompletedTask; }, TestContext.Current.CancellationToken);

            Assert.Equal(2, this._directory.Connects);
            Assert.True(this._directory.Opened[0].Disposed);
            Assert.Same(this._directory.Opened[1], LdapConnectionPool.Unwrap(used!));
            Assert.Equal(1, capture.Sum("beryllium.ldap.pool.reconnects", ("reason", "stale")));
        }

        [Fact]
        public async Task A_connection_known_to_be_closed_is_not_handed_out()
        {
            using LdapConnectionPool pool = this.Create();
            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);
            this._directory.Opened[0].Connected = false;

            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);

            Assert.Equal(2, this._directory.Connects);
        }

        [Fact]
        public async Task Connections_idle_past_the_idle_timeout_are_closed()
        {
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using LdapConnectionPool pool = this.Create(metrics: metrics);
            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);
            Assert.Equal(1, capture.Value("beryllium.ldap.pool.connections", "state", "idle"));

            this._time.Advance(TimeSpan.FromSeconds(240));
            Assert.False(this._directory.Opened[0].Disposed);
            this._time.Advance(TimeSpan.FromSeconds(120));

            Assert.True(this._directory.Opened[0].Disposed);
            Assert.Equal(0, capture.Value("beryllium.ldap.pool.connections", "state", "idle"));
            Assert.Equal(0, capture.Value("beryllium.ldap.pool.connections", "state", "busy"));
        }

        [Fact]
        public async Task Disposing_the_pool_closes_its_connections()
        {
            LdapConnectionPool pool = this.Create();
            await pool.ExecuteAsync(A1, Noop, TestContext.Current.CancellationToken);

            pool.Dispose();

            Assert.True(this._directory.Opened[0].Disposed);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.ExecuteAsync(A1, Noop, CancellationToken.None));
        }
    }
}