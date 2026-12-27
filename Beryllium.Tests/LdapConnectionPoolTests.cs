using System.Runtime.CompilerServices;

using Beryllium.Diagnostics;
using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    public sealed class LdapConnectionPoolTests
    {
        private const string A1 = "cn=a1,ou=accounts,o=sys";

        private readonly FakeLdap _directory = new();
        private readonly WatchedTimeProvider _time = new();

        private LdapConnectionPool Create(int workers = 2, int maxConnections = 8, BerylliumMetrics? metrics = null, string? password = "cms:pw",
            Func<Credentials, CancellationToken, Task<IPooledLdapConnection>>? connect = null, ILogger? logger = null, params DriverOptions[] more)
        {
            BerylliumOptions options = new()
            {
                WriterAccount = new Credentials { User = A1, Password = password },
                Pool = { MaxConnections = maxConnections, ValidateAfterSeconds = 60, IdleTimeoutSeconds = 300 },
                Drivers = [Filter("users", workers), .. more],
            };
            return new LdapConnectionPool(options, connect ?? this._directory.ConnectAsync, this._time, logger ?? NullLogger.Instance, metrics);
        }

        private static DriverOptions Filter(string name, int workers = 1) => new()
        {
            Name = name,
            Filter = { BaseDn = "o=org" },
            HandlerAssembly = TestPlugin.Assembly,
            HandlerClass = TestPlugin.Class,
            Workers = workers,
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

            Task run = pool.ExecuteAsync(static (c, ct) => c.DeleteAsync("cn=x,o=org", ct), TestContext.Current.CancellationToken);
            await this._directory.Hung.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await this._time.WaitForTimerAsync(TimeSpan.FromSeconds(30)); // the operation's time limit runs
            Assert.False(run.IsCompleted);
            this._time.Advance(TimeSpan.FromSeconds(29));
            Assert.False(run.IsCompleted);
            this._time.Advance(TimeSpan.FromSeconds(1));
            await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(2, this._directory.Connects);
            Assert.True(this._directory.Opened[0].WaitClosed()); // the request is abandoned with its connection
            Assert.Equal(["delete cn=x,o=org"], this._directory.Applied);
            Assert.Equal(1, capture.Sum("beryllium.ldap.pool.reconnects", ("reason", "connection-error")));
        }

        [Fact]
        public async Task A_second_timeout_goes_to_the_caller_as_an_LDAP_timeout()
        {
            using LdapConnectionPool pool = this.Create();
            this._directory.Hangs = static _ => true;

            Task run = pool.ExecuteAsync(static (c, ct) => c.DeleteAsync("cn=x,o=org", ct), TestContext.Current.CancellationToken);
            for (int i = 0; i < 2; i++)
            {
                await this._time.WaitForTimerAsync(TimeSpan.FromSeconds(30), i + 1); // the operation's time limit runs
                this._time.Advance(TimeSpan.FromSeconds(30));
            }

            LdapException ex = await Assert.ThrowsAsync<LdapException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Equal(LdapException.LdapTimeout, ex.ResultCode);
            Assert.True(LdapErrors.IsConnectionError(ex));
            Assert.All(this._directory.Opened, static c => Assert.True(c.WaitClosed()));
            Assert.Equal((Account: A1, Busy: 0, Idle: 0), pool.Snapshot());
        }

        [Fact]
        public async Task After_a_refused_bind_the_account_is_not_bound_again_for_the_pause()
        {
            using LdapConnectionPool pool = this.Create();
            this._directory.ConnectError = FakeLdap.Error(LdapException.InvalidCredentials);

            LdapException first = await Assert.ThrowsAsync<LdapException>(() => pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken));
            this._time.Advance(TimeSpan.FromSeconds(299));
            LdapException paused = await Assert.ThrowsAsync<LdapException>(() => pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken));

            Assert.Equal(LdapException.InvalidCredentials, first.ResultCode);
            Assert.Equal(LdapException.InvalidCredentials, paused.ResultCode);
            Assert.Contains("not binding again for another 1 s", paused.LdapErrorMessage);
            Assert.Equal(1, this._directory.Connects);

            this._directory.ConnectError = null;
            this._time.Advance(TimeSpan.FromSeconds(1));
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);
            Assert.Equal(2, this._directory.Connects);
        }

        [Fact]
        public async Task Until_a_bind_has_worked_callers_bind_one_at_a_time_so_a_wrong_password_is_tried_once()
        {
            int binds = 0;
            RecordingLogger<LdapConnectionPool> log = new();
            TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using LdapConnectionPool pool = this.Create(workers: 4, connect: async (_, _) =>
            {
                Interlocked.Increment(ref binds);
                await answer.Task;
                throw FakeLdap.Error(LdapException.InvalidCredentials);
            }, logger: log);

            Task[] calls = [.. Enumerable.Range(0, 4).Select(_ => pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken))];
            await Task.Delay(100, TestContext.Current.CancellationToken); // all four are waiting to bind
            answer.SetResult();

            foreach (Task call in calls)
            {
                LdapException ex = await Assert.ThrowsAsync<LdapException>(() => call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
                Assert.Equal(LdapException.InvalidCredentials, ex.ResultCode);
            }
            Assert.Equal(1, binds);
            // the callers told of the pause neither report a refused bind nor start the pause again
            Assert.Single(log.Lines, static l => l.Level == LogLevel.Error);
        }

        [Fact]
        public async Task Once_every_connection_has_closed_idle_callers_bind_one_at_a_time_again()
        {
            int binds = 0;
            bool refuse = false;
            TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using LdapConnectionPool pool = this.Create(workers: 4, connect: async (credentials, ct) =>
            {
                if (!Volatile.Read(ref refuse))
                {
                    return await this._directory.ConnectAsync(credentials, ct);
                }
                Interlocked.Increment(ref binds);
                await answer.Task;
                throw FakeLdap.Error(LdapException.InvalidCredentials);
            });
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken); // the bind works
            this._time.Advance(TimeSpan.FromSeconds(300));
            pool.CloseIdle(); // nothing open any more
            Volatile.Write(ref refuse, true); // the password expired meanwhile

            Task[] calls = [.. Enumerable.Range(0, 4).Select(_ => pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken))];
            await Task.Delay(100, TestContext.Current.CancellationToken);
            answer.SetResult();

            foreach (Task call in calls)
            {
                LdapException ex = await Assert.ThrowsAsync<LdapException>(() => call.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
                Assert.Equal(LdapException.InvalidCredentials, ex.ResultCode);
            }
            Assert.Equal(1, binds);
        }

        [Fact]
        public async Task Once_a_bind_has_worked_connections_open_side_by_side()
        {
            bool bound = false;
            int opening = 0;
            TaskCompletionSource twoOpening = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource busy = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using LdapConnectionPool pool = this.Create(workers: 4, connect: async (credentials, ct) =>
            {
                if (Volatile.Read(ref bound))
                {
                    if (Interlocked.Increment(ref opening) == 2)
                    {
                        twoOpening.SetResult();
                    }
                    await twoOpening.Task.WaitAsync(ct); // no connection opens until a second one is opening too
                }
                return await this._directory.ConnectAsync(credentials, ct);
            });
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);
            Volatile.Write(ref bound, true);

            Task[] calls = [.. Enumerable.Range(0, 4).Select(_ => pool.ExecuteAsync((_, _) => busy.Task, TestContext.Current.CancellationToken))];

            await twoOpening.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            busy.SetResult();
            await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task Opening_a_connection_without_an_answer_times_out_and_frees_the_slot()
        {
            TaskCompletionSource<IPooledLdapConnection> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using LdapConnectionPool pool = this.Create(workers: 1, connect: (_, _) => answer.Task); // ignores the token

            Task run = pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);
            await this._time.WaitForTimerAsync(TimeSpan.FromSeconds(60));
            this._time.Advance(TimeSpan.FromSeconds(59));
            Assert.False(run.IsCompleted);
            this._time.Advance(TimeSpan.FromSeconds(1)); // ConnectTimeoutSeconds + OperationTimeoutSeconds

            LdapException ex = await Assert.ThrowsAsync<LdapException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Equal(LdapException.LdapTimeout, ex.ResultCode);
            Assert.Equal((Account: A1, Busy: 0, Idle: 0), pool.Snapshot());

            FakeLdapConnection late = new(this._directory);
            answer.SetResult(late); // the bind answers after all: that connection is closed, not leaked
            for (int i = 0; i < 100 && !late.Disposed; i++)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Assert.True(late.Disposed);
        }

        [Fact]
        public async Task An_operation_that_fails_after_its_caller_stopped_is_observed()
        {
            string marker = "late failure " + Guid.NewGuid();
            int unobserved = 0;
            void Watch(object? sender, UnobservedTaskExceptionEventArgs e)
            {
                if (e.Exception.Flatten().InnerExceptions.Any(x => x.Message == marker))
                {
                    Interlocked.Increment(ref unobserved);
                }
            }
            EventHandler<UnobservedTaskExceptionEventArgs> watch = Watch;
            TaskScheduler.UnobservedTaskException += watch;
            try
            {
                await this.StopThenFailAsync(marker);
                for (int i = 0; i < 3; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
                Assert.Equal(0, unobserved);
            }
            finally
            {
                TaskScheduler.UnobservedTaskException -= watch;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private async Task StopThenFailAsync(string marker)
        {
            TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using LdapConnectionPool pool = this.Create(workers: 1,
                connect: (_, _) => Task.FromResult<IPooledLdapConnection>(new AnsweringConnection(asked, answer.Task)));
            using CancellationTokenSource stop = new();

            Task run = pool.ExecuteAsync(static (c, ct) => c.DeleteAsync("cn=x,o=org", ct), stop.Token); // ignores the token
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            answer.SetException(new IOException(marker)); // the closed connection fails the request afterwards
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        /// <summary>
        /// Like Novell's: the request methods wait for the answer synchronously before they return a task, and closing the
        /// connection waits too (here until <paramref name="release"/> is set).
        /// </summary>
        private sealed class BlockingConnection(ManualResetEventSlim release) : IPooledLdapConnection
        {
            /// <summary>Completes when a request starts to block.</summary>
            public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool Connected => true;

            public Task AddAsync(LdapEntry entry, CancellationToken cancellationToken) => this.Block();

            public Task DeleteAsync(string dn, CancellationToken cancellationToken) => this.Block();

            public Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken) => this.Block();

            public Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken) => this.Block();

            public Task<bool> HasValueAsync(string dn, string attribute, byte[] value, CancellationToken cancellationToken) => Task.FromResult(true);

            public Task<LdapEntry?> ReadAsync(string dn, string[] attributes, CancellationToken cancellationToken) => Task.FromResult<LdapEntry?>(null);

            public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public void Dispose() => release.Wait();

            private Task Block()
            {
                this.Blocked.TrySetResult();
                release.Wait();
                return Task.CompletedTask;
            }
        }

        [Fact]
        public async Task Stopping_ends_a_request_that_blocks_before_it_returns_a_task()
        {
            using ManualResetEventSlim release = new();
            BlockingConnection connection = new(release);
            using LdapConnectionPool pool = this.Create(workers: 1, connect: (_, _) => Task.FromResult<IPooledLdapConnection>(connection));
            using CancellationTokenSource stop = new();
            try
            {
                Task run = Task.Run(() => pool.ExecuteAsync(static (c, ct) => c.DeleteAsync("cn=x,o=org", ct), stop.Token), CancellationToken.None);
                await connection.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                await stop.CancelAsync();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
            }
            finally
            {
                release.Set();
            }
        }

        [Fact]
        public async Task A_request_that_blocks_before_it_returns_a_task_times_out()
        {
            using ManualResetEventSlim release = new();
            using LdapConnectionPool pool = this.Create(workers: 1,
                connect: (_, _) => Task.FromResult<IPooledLdapConnection>(new BlockingConnection(release)));
            try
            {
                Task run = Task.Run(() => pool.ExecuteAsync(static (c, ct) => c.DeleteAsync("cn=x,o=org", ct), CancellationToken.None), CancellationToken.None);
                // The pool tries a second connection after the first times out; keep the clock going until it gives up.
                for (int i = 0; i < 100 && !run.IsCompleted; i++)
                {
                    await Task.Delay(50, CancellationToken.None);
                    this._time.Advance(TimeSpan.FromSeconds(30));
                }

                LdapException ex = await Assert.ThrowsAsync<LdapException>(() => run.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
                Assert.Equal(LdapException.LdapTimeout, ex.ResultCode);
            }
            finally
            {
                release.Set();
            }
        }

        /// <summary>
        /// A connection whose operations answer when <paramref name="answer"/> does, whatever the token;
        /// <paramref name="asked"/> completes when the first one starts.
        /// </summary>
        private sealed class AnsweringConnection(TaskCompletionSource asked, Task answer) : IPooledLdapConnection
        {
            public bool Connected => true;

            public Task AddAsync(LdapEntry entry, CancellationToken cancellationToken) => this.Answer();

            public Task DeleteAsync(string dn, CancellationToken cancellationToken) => this.Answer();

            public Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken) => this.Answer();

            public Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken) => this.Answer();

            public Task<bool> HasValueAsync(string dn, string attribute, byte[] value, CancellationToken cancellationToken) => Task.FromResult(true);

            public Task<LdapEntry?> ReadAsync(string dn, string[] attributes, CancellationToken cancellationToken) => Task.FromResult<LdapEntry?>(null);

            public Task PingAsync(CancellationToken cancellationToken) => this.Answer();

            public void Dispose()
            {
            }

            private Task Answer()
            {
                asked.TrySetResult();
                return answer;
            }
        }

        [Fact]
        public async Task One_connection_serves_an_account_call_after_call()
        {
            using LdapConnectionPool pool = this.Create();
            List<IPooledLdapConnection> used = [];

            for (int i = 0; i < 3; i++)
            {
                await pool.ExecuteAsync((c, _) => { used.Add(LdapConnectionPool.Unwrap(c)); return Task.CompletedTask; }, TestContext.Current.CancellationToken);
            }

            Assert.Equal(1, this._directory.Connects);
            Assert.Single(used.Distinct());
            Assert.Equal((Account: A1, Busy: 0, Idle: 1), pool.Snapshot());
        }

        [Fact]
        public void Without_a_writer_password_the_pool_cannot_write()
        {
            using LdapConnectionPool pool = this.Create(password: null);

            Assert.False(pool.CanWrite);
            Assert.Null(pool.AccountDn);
            Assert.Equal(0, pool.MaxSize);
            Assert.Null(pool.Snapshot());
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                pool.ExecuteAsync(Noop, CancellationToken.None).GetAwaiter().GetResult());
            Assert.Contains("Beryllium:WriterAccount", ex.Message);
            Assert.Equal(0, this._directory.Connects);
        }

        [Fact]
        public void The_pool_gets_as_many_connections_as_all_filters_have_workers_up_to_the_maximum()
        {
            using LdapConnectionPool three = this.Create(workers: 3);
            using LdapConnectionPool five = this.Create(workers: 3, more: Filter("groups", workers: 2));
            using LdapConnectionPool capped = this.Create(workers: 3, maxConnections: 4, more: Filter("groups", workers: 12));

            Assert.True(three.CanWrite);
            Assert.Equal(A1, three.AccountDn);
            Assert.Equal(3, three.MaxSize);
            Assert.Equal(5, five.MaxSize);
            Assert.Equal(4, capped.MaxSize);
        }

        [Fact]
        public async Task Callers_beyond_the_pool_size_wait_for_a_free_connection()
        {
            using LdapConnectionPool pool = this.Create(workers: 1);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource firstRunning = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool secondRan = false;

            Task first = pool.ExecuteAsync(async (_, _) => { firstRunning.SetResult(); await release.Task; }, CancellationToken.None);
            await firstRunning.Task;
            Task second = pool.ExecuteAsync((_, _) => { secondRan = true; return Task.CompletedTask; }, CancellationToken.None);
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.False(secondRan);
            Assert.Equal((Account: A1, Busy: 1, Idle: 0), pool.Snapshot());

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

            await pool.ExecuteAsync((_, _) => ++runs == 1 ? throw FakeLdap.Error(LdapException.ServerDown) : Task.CompletedTask,
                TestContext.Current.CancellationToken);

            Assert.Equal(2, runs);
            Assert.Equal(2, this._directory.Connects);
            Assert.True(this._directory.Opened[0].WaitClosed());
            Assert.False(this._directory.Opened[1].Disposed);
            Assert.Equal(1, capture.Sum("beryllium.ldap.pool.reconnects", ("account", A1), ("reason", "connection-error")));
        }

        [Fact]
        public async Task The_second_try_does_not_take_another_idle_connection_that_may_be_as_broken()
        {
            using LdapConnectionPool pool = this.Create(workers: 2);
            TaskCompletionSource bothOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int busy = 0;
            await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => pool.ExecuteAsync((_, _) =>
            {
                if (Interlocked.Increment(ref busy) == 2)
                {
                    bothOpen.SetResult();
                }
                return bothOpen.Task;
            }, TestContext.Current.CancellationToken)));
            Assert.Equal((Account: A1, Busy: 0, Idle: 2), pool.Snapshot());

            // The server restarts: both look connected and were used a moment ago, so neither is checked first.
            IPooledLdapConnection[] stale = [.. this._directory.Opened];
            await pool.ExecuteAsync((c, _) => stale.Contains(LdapConnectionPool.Unwrap(c)) ? throw FakeLdap.Error(LdapException.ServerDown) : Task.CompletedTask,
                TestContext.Current.CancellationToken);

            Assert.Equal(3, this._directory.Connects);
        }

        [Theory]
        [InlineData(LdapException.ConnectError)]
        [InlineData(LdapException.LdapTimeout)]
        public async Task A_second_connection_error_goes_to_the_caller(int resultCode)
        {
            using LdapConnectionPool pool = this.Create();
            int runs = 0;

            LdapException ex = await Assert.ThrowsAsync<LdapException>(() => pool.ExecuteAsync(
                (_, _) => { runs++; throw FakeLdap.Error(resultCode); }, TestContext.Current.CancellationToken));

            Assert.Equal(resultCode, ex.ResultCode);
            Assert.Equal(2, runs);
            Assert.All(this._directory.Opened, static c => Assert.True(c.WaitClosed()));
            Assert.Equal((Account: A1, Busy: 0, Idle: 0), pool.Snapshot());
        }

        [Fact]
        public async Task An_IO_error_counts_as_a_connection_error()
        {
            using LdapConnectionPool pool = this.Create();
            int runs = 0;

            await pool.ExecuteAsync((_, _) => ++runs == 1 ? throw new IOException("reset") : Task.CompletedTask,
                TestContext.Current.CancellationToken);

            Assert.Equal(2, runs);
        }

        [Fact]
        public async Task An_error_about_the_operation_keeps_the_connection()
        {
            using LdapConnectionPool pool = this.Create();

            await Assert.ThrowsAsync<LdapException>(() => pool.ExecuteAsync(
                (_, _) => throw FakeLdap.Error(LdapException.NoSuchObject), TestContext.Current.CancellationToken));
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);

            Assert.Equal(1, this._directory.Connects);
            Assert.False(this._directory.Opened[0].Disposed);
        }

        [Fact]
        public async Task A_connection_stopped_during_work_is_not_used_again()
        {
            using LdapConnectionPool pool = this.Create();
            using CancellationTokenSource stop = new();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pool.ExecuteAsync(async (_, ct) =>
            {
                await stop.CancelAsync();
                ct.ThrowIfCancellationRequested();
            }, stop.Token));
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);

            Assert.Equal(2, this._directory.Connects);
            // Closed on the thread pool, since a request may still be holding it.
            Assert.True(this._directory.Opened[0].WaitClosed());
        }

        [Fact]
        public async Task A_failed_connect_goes_to_the_caller_and_frees_the_slot()
        {
            using LdapConnectionPool pool = this.Create(workers: 1);
            this._directory.ConnectError = FakeLdap.Error(LdapException.ConnectError);

            await Assert.ThrowsAsync<LdapException>(() => pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken));
            this._directory.ConnectError = null;
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);

            Assert.Equal(2, this._directory.Connects);
            Assert.Single(this._directory.Opened);
        }

        [Fact]
        public async Task A_connection_idle_past_the_validation_time_is_checked_before_use()
        {
            using LdapConnectionPool pool = this.Create();
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);

            this._time.Advance(TimeSpan.FromSeconds(59));
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);
            Assert.Equal(0, this._directory.Opened[0].Pings);

            this._time.Advance(TimeSpan.FromSeconds(60));
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);
            Assert.Equal(1, this._directory.Opened[0].Pings);
            Assert.Equal(1, this._directory.Connects);
        }

        [Fact]
        public async Task An_idle_connection_the_server_dropped_is_replaced()
        {
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using LdapConnectionPool pool = this.Create(metrics: metrics);
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);
            this._directory.Opened[0].PingError = FakeLdap.Error(LdapException.ServerDown);

            this._time.Advance(TimeSpan.FromSeconds(61));
            IPooledLdapConnection? used = null;
            await pool.ExecuteAsync((c, _) => { used = c; return Task.CompletedTask; }, TestContext.Current.CancellationToken);

            Assert.Equal(2, this._directory.Connects);
            Assert.True(this._directory.Opened[0].WaitClosed());
            Assert.Same(this._directory.Opened[1], LdapConnectionPool.Unwrap(used!));
            Assert.Equal(1, capture.Sum("beryllium.ldap.pool.reconnects", ("reason", "stale")));
        }

        [Fact]
        public async Task A_connection_known_to_be_closed_is_not_handed_out()
        {
            using LdapConnectionPool pool = this.Create();
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);
            this._directory.Opened[0].Connected = false;

            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);

            Assert.Equal(2, this._directory.Connects);
        }

        [Fact]
        public async Task Connections_idle_past_the_idle_timeout_are_closed()
        {
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using LdapConnectionPool pool = this.Create(metrics: metrics);
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);
            Assert.Equal(1, capture.Value("beryllium.ldap.pool.connections", "state", "idle"));

            this._time.Advance(TimeSpan.FromSeconds(240));
            Assert.False(this._directory.Opened[0].Disposed);
            this._time.Advance(TimeSpan.FromSeconds(120));

            Assert.True(this._directory.Opened[0].WaitClosed());
            Assert.Equal(0, capture.Value("beryllium.ldap.pool.connections", "state", "idle"));
            Assert.Equal(0, capture.Value("beryllium.ldap.pool.connections", "state", "busy"));
        }

        [Fact]
        public async Task Disposing_the_pool_closes_its_connections()
        {
            LdapConnectionPool pool = this.Create();
            await pool.ExecuteAsync(Noop, TestContext.Current.CancellationToken);

            pool.Dispose();

            Assert.True(this._directory.Opened[0].WaitClosed());
            await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.ExecuteAsync(Noop, CancellationToken.None));
        }
    }
}