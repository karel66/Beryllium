using System.Diagnostics;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    /// <summary>What happens before the monitor connects: handlers, spool folders and credentials. Nothing here reaches a server.</summary>
    public sealed class MonitorStartupTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-startup-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(this._dir))
            {
                Directory.Delete(this._dir, recursive: true);
            }
        }

        private static EventMonitor Monitor(BerylliumOptions options, IFilterHandlerFactory handlers) =>
            new(options, new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                handlers, NullLogger<EventMonitor>.Instance);

        [Fact]
        public async Task Handlers_already_made_are_disposed_when_a_later_one_fails()
        {
            DisposableHandler first = new();
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Filters = [new() { Name = "first", BaseDn = "o=x" }, new() { Name = "second", BaseDn = "o=x" }],
            };
            Factory factory = new(f => f.Name == "first" ? first : throw new InvalidOperationException("second cannot be built"));

            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Monitor(options, factory).RunAsync(TestContext.Current.CancellationToken));

            Assert.Equal("second cannot be built", ex.Message);
            Assert.True(first.Disposed);
        }

        [Fact]
        public async Task Filters_with_the_same_name_are_refused()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PendingEventsDirectory = this._dir,
                Filters = [new() { Name = "users", BaseDn = "o=x" }, new() { Name = "users", BaseDn = "ou=y,o=x" }],
            };

            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Monitor(options, new Factory(_ => new DisposableHandler())).RunAsync(TestContext.Current.CancellationToken));

            Assert.Contains("More than one filter is named \"users\"", ex.Message);
            Assert.False(Directory.Exists(this._dir));
        }

        [Fact]
        public async Task A_DN_without_a_password_is_never_bound_anonymously()
        {
            BerylliumOptions options = new() { Host = "localhost" };
            LdapConnectionFactory factory = new(options, NullLogger<LdapConnectionFactory>.Instance);

            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                factory.CreateBoundConnectionAsync("cn=a1,ou=accounts,o=x", "", TestContext.Current.CancellationToken));
            Assert.Contains("No password configured for cn=a1,ou=accounts,o=x", ex.Message);
        }

        [Theory]
        [InlineData(LdapException.ServerDown, false)]
        [InlineData(LdapException.ConnectError, false)]
        [InlineData(LdapException.LdapTimeout, false)]
        [InlineData(LdapException.Other, false)]
        [InlineData(LdapException.Busy, false)]
        [InlineData(LdapException.Unavailable, false)]
        [InlineData(LdapException.OperationsError, false)]
        [InlineData(LdapException.InvalidCredentials, false)]
        [InlineData(LdapException.ProtocolError, true)]
        [InlineData(LdapException.DecodingError, true)]
        public void Only_failures_that_are_not_about_the_server_count_against_an_event(int code, bool counts) =>
            Assert.Equal(counts, FilterChecker.CountsAgainstEvent(new LdapException("x", code, null)));

        [Fact]
        public void Other_exceptions_count_against_the_event_but_IO_errors_do_not()
        {
            Assert.True(FilterChecker.CountsAgainstEvent(new InvalidOperationException()));
            Assert.False(FilterChecker.CountsAgainstEvent(new IOException()));
            Assert.False(FilterChecker.CountsAgainstEvent(new System.Net.Sockets.SocketException()));
        }

        [Fact]
        public async Task Stopping_the_service_cancels_a_retrying_handler_at_once_and_keeps_events_on_disk()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PendingEventsDirectory = this._dir,
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }],
            };
            TaskCompletionSource enteredFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler handler = new(async (_, ct) =>
            {
                enteredFirst.TrySetResult();
                await Task.Delay(TimeSpan.FromMinutes(5), ct); // simulates a handler waiting on a down system
            });

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), NullLogger<EventMonitor>.Instance)
            {
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=first,ou=users,o=x"));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=second,ou=users,o=x"));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Shutdown took {sw.Elapsed}, expected immediate cancellation.");

            // Both the in-flight event and the buffered second event remain on disk for the next run.
            using EventSpool spool = new(this._dir, NullLogger.Instance, "users");
            Assert.Equal(["cn=first,ou=users,o=x", "cn=second,ou=users,o=x"], spool.Load().Select(e => e.Change.Dn));
        }

        [Fact]
        public async Task When_the_stream_closes_workers_go_on_with_queued_events_without_cancellation()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                ReconnectDelaySeconds = 60,
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }],
            };
            List<(string Dn, bool WasCancelled)> handled = [];
            TaskCompletionSource bothDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler handler = new(async (change, ct) =>
            {
                await Task.Delay(50, CancellationToken.None);
                lock (handled)
                {
                    handled.Add((change.Dn, ct.IsCancellationRequested));
                    if (handled.Count == 2)
                    {
                        bothDone.TrySetResult();
                    }
                }
            });

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), NullLogger<EventMonitor>.Instance)
            {
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=first,ou=users,o=x"));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=second,ou=users,o=x"));
                    writer.TryComplete(); // stream closed on its own
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await bothDone.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal([("cn=first,ou=users,o=x", false), ("cn=second,ou=users,o=x", false)], handled);

            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task A_reconnect_neither_cancels_a_handler_in_flight_nor_hands_its_events_over_again()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PendingEventsDirectory = this._dir,
                ReconnectDelaySeconds = 1,
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }],
            };
            TaskCompletionSource enteredFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource reconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource bothDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<(string Dn, bool Replayed, bool Cancelled)> handled = [];
            DelegateHandler handler = new(async (change, ct) =>
            {
                if (change.Dn.StartsWith("cn=first", StringComparison.Ordinal))
                {
                    enteredFirst.TrySetResult();
                    // A slow downstream call, still running when the stream drops and comes back.
                    await reconnected.Task.WaitAsync(ct).ContinueWith(static _ => { }, TaskScheduler.Default);
                }
                lock (handled)
                {
                    handled.Add((change.Dn, change.Replayed, ct.IsCancellationRequested));
                    if (handled.Count == 2)
                    {
                        bothDone.TrySetResult();
                    }
                }
            });

            int session = 0;
            System.Threading.Channels.ChannelWriter<EdirEvent>? first = null;
            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), NullLogger<EventMonitor>.Instance)
            {
                StopTimeout = TimeSpan.FromMilliseconds(200),
                CancelTimeout = TimeSpan.FromMilliseconds(200),
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    if (Interlocked.Increment(ref session) == 1)
                    {
                        first = writer;
                        writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=first,ou=users,o=x"));
                        writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=second,ou=users,o=x"));
                    }
                    else
                    {
                        reconnected.TrySetResult();
                    }
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            first!.TryComplete(); // the stream drops while the handler is busy
            await bothDone.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await Task.Delay(200, TestContext.Current.CancellationToken); // a replay would show up here
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal([("cn=first,ou=users,o=x", false, false), ("cn=second,ou=users,o=x", false, false)], handled);
        }

        [Fact]
        public async Task A_worker_stuck_at_shutdown_is_reported_in_its_filters_trace_file()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Filters = [new() { Name = "stuck", BaseDn = "ou=a,o=x" }],
            };
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler handler = new(async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task; // ignores its cancellation token
            });
            FilterTagLogger logger = new();
            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), logger)
            {
                StopTimeout = TimeSpan.FromMilliseconds(100),
                CancelTimeout = TimeSpan.FromMilliseconds(100),
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=a1,ou=a,o=x"));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                await stop.CancelAsync();
                await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            }
            finally
            {
                release.TrySetResult();
            }

            List<(Microsoft.Extensions.Logging.LogLevel Level, string Message, object? Filter)> lines = logger.Lines;
            Assert.Contains(lines, l => l.Message.Contains("ignores the cancellation token", StringComparison.Ordinal));
            Assert.All(lines.Where(l => l.Message.Contains("stuck", StringComparison.Ordinal)), l => Assert.Equal("stuck", l.Filter));
        }

        [Fact]
        public async Task A_handler_that_ignores_cancellation_does_not_hold_up_the_reconnect_for_other_filters()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                ReconnectDelaySeconds = 1,
                Filters = [new() { Name = "stuck", BaseDn = "ou=a,o=x" }, new() { Name = "other", BaseDn = "ou=b,o=x" }],
            };
            TaskCompletionSource enteredStuck = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource otherHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Factory factory = new(f => f.Name == "stuck"
                ? new DelegateHandler(async (_, _) =>
                {
                    enteredStuck.TrySetResult();
                    await release.Task; // ignores its cancellation token
                })
                : new DelegateHandler((_, _) =>
                {
                    otherHandled.TrySetResult();
                    return Task.CompletedTask;
                }));

            int session = 0;
            System.Threading.Channels.ChannelWriter<EdirEvent>? first = null;
            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                factory, NullLogger<EventMonitor>.Instance)
            {
                StopTimeout = TimeSpan.FromMilliseconds(100),
                CancelTimeout = TimeSpan.FromMilliseconds(100),
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    if (Interlocked.Increment(ref session) == 1)
                    {
                        first = writer;
                        writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=a1,ou=a,o=x"));
                    }
                    else
                    {
                        writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=b1,ou=b,o=x"));
                    }
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            try
            {
                await enteredStuck.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                first!.TryComplete(); // the stream drops while the handler is stuck
                await otherHandled.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }
            finally
            {
                release.TrySetResult();
                await stop.CancelAsync();
                await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            }
        }

        [Fact]
        public async Task Changes_by_the_writer_account_reach_no_filter()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                ReconnectDelaySeconds = 60,
                WriterAccount = new Credentials { User = "cn=writer,o=x" },
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }, new() { Name = "people", BaseDn = "o=x" }],
            };
            List<(string Filter, string Dn)> handled = [];
            TaskCompletionSource bothDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler handler = new((change, _) =>
            {
                lock (handled)
                {
                    handled.Add((change.FilterName, change.Dn));
                    if (handled.Count == 2)
                    {
                        bothDone.TrySetResult();
                    }
                }
                return Task.CompletedTask;
            });

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), NullLogger<EventMonitor>.Instance)
            {
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    // One worker per filter: had the writer's change been queued, it would be handled before the admin's.
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData,
                        Perpetrator: "CN=Writer, O=x", Entry: "cn=written,ou=users,o=x"));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData,
                        Perpetrator: "cn=admin,o=x", Entry: "cn=made,ou=users,o=x"));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await bothDone.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal([("people", "cn=made,ou=users,o=x"), ("users", "cn=made,ou=users,o=x")], handled.Order());
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        public async Task Stopping_the_service_waits_only_the_cancel_timeout_for_a_handler_that_ignores_its_token(int workers)
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                ReconnectDelaySeconds = 60,
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x", Workers = workers }],
            };
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ManualResetEventSlim release = new();
            DelegateHandler handler = new((_, _) =>
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None); // ignores its cancellation token
                return Task.CompletedTask;
            });

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), NullLogger<EventMonitor>.Instance)
            {
                StopTimeout = TimeSpan.FromSeconds(30),
                CancelTimeout = TimeSpan.FromMilliseconds(500),
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=first,ou=users,o=x"));
                    writer.TryComplete(); // the session ends on its own; the worker keeps its handler call
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            try
            {
                Task run = Task.Run(() => monitor.RunAsync(stop.Token), TestContext.Current.CancellationToken);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                await Task.Delay(300, TestContext.Current.CancellationToken); // the session has ended; the handler is still blocked

                Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                await stop.CancelAsync();
                await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Shutdown took {sw.Elapsed}, expected about the 0.5 s cancel timeout.");
            }
            finally
            {
                release.Set();
            }
        }

        [Fact]
        public async Task A_faulting_worker_does_not_cancel_a_sibling_workers_in_flight_handler()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                ReconnectDelaySeconds = 60,
                Filters =
                [
                    new() { Name = "healthy", BaseDn = "ou=users,o=x" },
                    new() { Name = "faulty", BaseDn = "ou=users,o=x", LdapFilter = "(objectClass=Person)" },
                ],
            };
            TaskCompletionSource enteredHealthy = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> healthyFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            System.Threading.Channels.ChannelWriter<EdirEvent>? streamWriter = null;

            Factory factory = new(f => f.Name == "healthy"
                ? new DelegateHandler(async (_, ct) =>
                {
                    enteredHealthy.TrySetResult();
                    await Task.Delay(150, CancellationToken.None); // stays in flight while "faulty" fails and ends the session
                    healthyFinished.TrySetResult(ct.IsCancellationRequested);
                })
                : new DisposableHandler());

            int readerCall = 0;
            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                factory, NullLogger<EventMonitor>.Instance)
            {
                ConnectReader = _ =>
                {
                    // 1st call: "healthy" gets null (no LDAP needed). 2nd call: "faulty" gets an unconnected LdapConnection,
                    // and its reconnect attempt (3rd call) throws ServerDown to fault the worker.
                    int n = Interlocked.Increment(ref readerCall);
                    if (n == 1)
                    {
                        return Task.FromResult<LdapConnection?>(null);
                    }

                    if (n == 2)
                    {
                        return Task.FromResult<LdapConnection?>(new LdapConnection());
                    }

                    throw new LdapException("server down", LdapException.ServerDown, null);
                },
                StartStream = (writer, _) =>
                {
                    streamWriter = writer;
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await monitor.Ready.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            streamWriter!.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=a,ou=users,o=x"));
            await enteredHealthy.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            bool wasCancelled = await healthyFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(wasCancelled);

            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task The_monitor_reports_its_stream_queues_and_pending_events()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PendingEventsDirectory = this._dir,
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }],
            };
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler handler = new(async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct); // a receiver that does not answer
            });
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), NullLogger<EventMonitor>.Instance, metrics)
            {
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=first,ou=users,o=x"));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=second,ou=users,o=x"));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=other,ou=groups,o=x"));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal(1, capture.Value("beryllium.stream.connected"));
            Assert.Equal(3, capture.Sum("beryllium.stream.events")); // read, whether or not a filter wants them
            Assert.Equal(1, capture.Sum("beryllium.stream.sessions"));
            Assert.Equal(1, capture.Value("beryllium.delivery.queue.depth", "filter", "users")); // the second waits behind the first
            Assert.Equal(0, capture.Value("beryllium.check.queue.depth", "checker", "#1"));
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (capture.Value("beryllium.spool.pending", "filter", "users") != 2 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(BerylliumMetrics.SpoolCacheTime / 5, TestContext.Current.CancellationToken);
            }

            Assert.Equal(2, capture.Value("beryllium.spool.pending", "filter", "users"));
            Assert.Equal(0, capture.Value("beryllium.spool.poison", "filter", "users"));

            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal(0, capture.Value("beryllium.stream.connected"));
            Assert.Empty(capture.Observe("beryllium.delivery.queue.depth"));
            Assert.Empty(capture.Observe("beryllium.spool.pending")); // the database is closed
        }

        [Fact]
        public async Task A_value_removed_from_an_entry_created_again_is_reported_even_when_its_filter_takes_no_adds()
        {
            // The filter sees the delete and the mail removal, but not what shows the entry exists again: the create
            // (no Add in ChangeTypes) and the values it was created with (not mail).
            const string jane = "cn=jane,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x", ChangeTypes = ChangeTypes.Delete | ChangeTypes.Modify, Attributes = ["mail"] }],
            };
            TaskCompletionSource bothDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<DirectoryChangeType> handled = [];
            DelegateHandler handler = new((change, _) =>
            {
                lock (handled)
                {
                    handled.Add(change.ChangeType);
                    if (handled.Count == 2)
                    {
                        bothDone.TrySetResult();
                    }
                }

                return Task.CompletedTask;
            });

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), NullLogger<EventMonitor>.Instance)
            {
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    writer.TryWrite(new EdirEvent((int)EdirEventType.DeleteEntry, 1, EdirEventDataType.EntryEventData, Entry: jane));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: jane));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Entry: jane,
                        Attribute: "cn", Value: "jane"u8.ToArray()));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.DeleteValue, 1, EdirEventDataType.ValueEventData, Entry: jane,
                        Attribute: "mail", Value: "jane@x"u8.ToArray()));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await bothDone.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal([DirectoryChangeType.Delete, DirectoryChangeType.Modify], handled);

            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task An_event_is_stamped_with_the_monitors_clock()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }],
            };
            FakeTimeProvider time = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
            TaskCompletionSource<DateTimeOffset> detected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler handler = new((change, _) =>
            {
                detected.TrySetResult(change.DetectedAt);
                return Task.CompletedTask;
            });

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), NullLogger<EventMonitor>.Instance, time: time)
            {
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    // No event timestamp: DetectedAt is when the service received it.
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=jane,ou=users,o=x"));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            Assert.Equal(time.GetUtcNow(), await detected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task Unchecked_events_dropped_at_a_stop_without_PersistPendingEvents_are_not_said_to_be_kept()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x", LdapFilter = "(title=x)" }],
            };
            TaskCompletionSource checking = new(TaskCreationOptions.RunContinuationsAsynchronously);
            FilterTagLogger logger = new();

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => new DelegateHandler(static (_, _) => Task.CompletedTask)), logger)
            {
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                CheckOverride = async (_, _, ct) =>
                {
                    checking.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct); // the search never answers; the stop aborts it
                    return FilterCheckResult.Match;
                },
                StartStream = (writer, _) =>
                {
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=jane,ou=users,o=x"));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=jane,ou=users,o=x"));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await checking.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            List<(Microsoft.Extensions.Logging.LogLevel Level, string Message, object? Filter)> lines = logger.Lines;
            Assert.Contains(lines, static l => l.Message.Contains("not checked yet are dropped", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, static l => l.Message.Contains("kept for the next session", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_value_removal_kept_across_a_reconnect_is_checked_against_the_directory()
        {
            const string hold = "cn=hold,ou=users,o=x";
            const string jane = "cn=jane,ou=users,o=x";
            const string after = "cn=after,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PendingEventsDirectory = this._dir,
                ReconnectDelaySeconds = 1,
                FilterCheckWorkers = 1,
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x", LdapFilter = "(title=x)" }],
            };
            TaskCompletionSource afterHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<(string Dn, DirectoryChangeType Type)> handled = [];
            DelegateHandler handler = new((change, _) =>
            {
                lock (handled)
                {
                    handled.Add((change.Dn, change.ChangeType));
                    if (change.Dn == after)
                    {
                        afterHandled.TrySetResult();
                    }
                }
                return Task.CompletedTask;
            });

            int session = 0;
            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), NullLogger<EventMonitor>.Instance)
            {
                StopTimeout = TimeSpan.FromMilliseconds(50),
                CancelTimeout = TimeSpan.FromMilliseconds(50),
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                CheckOverride = async (_, _, ct) =>
                {
                    if (Volatile.Read(ref session) == 1)
                    {
                        await Task.Delay(Timeout.Infinite, ct); // holds the first session's check until reconnect
                    }
                    return FilterCheckResult.Match; // jane exists again in the new session
                },
                StartStream = (writer, _) =>
                {
                    if (Interlocked.Increment(ref session) == 1)
                    {
                        writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: hold));
                        writer.TryWrite(new EdirEvent((int)EdirEventType.DeleteEntry, 1, EdirEventDataType.EntryEventData, Entry: jane));
                        writer.TryWrite(new EdirEvent((int)EdirEventType.DeleteValue, 1, EdirEventDataType.ValueEventData, Entry: jane,
                            Attribute: "mail", Value: "jane@x"u8.ToArray()));
                        writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: after));
                        writer.TryComplete();
                    }
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await afterHandled.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal([(hold, DirectoryChangeType.Add), (jane, DirectoryChangeType.Delete), (jane, DirectoryChangeType.Modify), (after, DirectoryChangeType.Add)], handled);
        }

        [Fact]
        public async Task Password_value_events_with_options_or_OID_never_reach_a_handler()
        {
            const string jane = "cn=jane,ou=users,o=x";
            const string after = "cn=after,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                PasswordAttributes = ["2.5.4.35", "privateKey;binary"],
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }],
            };
            TaskCompletionSource afterHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<(string Dn, string? Attribute)> handled = [];
            DelegateHandler handler = new((change, _) =>
            {
                lock (handled)
                {
                    handled.Add((change.Dn, change.AttributeChanges is [AttributeChange first, ..] ? first.Attribute : null));
                    if (change.Dn == after)
                    {
                        afterHandled.TrySetResult();
                    }
                }
                return Task.CompletedTask;
            });

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), NullLogger<EventMonitor>.Instance)
            {
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    writer.TryWrite(new EdirEvent((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Entry: jane,
                        Attribute: "userPassword", Value: "s1"u8.ToArray()));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Entry: jane,
                        Attribute: "userPassword;binary", Value: "s2"u8.ToArray()));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Entry: jane,
                        Attribute: "2.5.4.35", Value: "s3"u8.ToArray()));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Entry: jane,
                        Attribute: "privateKey", Value: "s4"u8.ToArray()));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: after));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await afterHandled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal([(after, null)], handled);
        }

        [Fact]
        public async Task Stopping_waits_the_cancel_timeout_on_the_monitors_clock()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }],
            };
            FakeTimeProvider time = new();
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler handler = new(async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task; // ignores its cancellation token
            });

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new Factory(_ => handler), NullLogger<EventMonitor>.Instance, time: time)
            {
                CancelTimeout = TimeSpan.FromMinutes(5),
                ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
                StartStream = (writer, _) =>
                {
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=jane,ou=users,o=x"));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                await stop.CancelAsync();
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                while (!run.IsCompleted && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(10, TestContext.Current.CancellationToken);
                    time.Advance(TimeSpan.FromMinutes(5));
                }

                await run.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            }
            finally
            {
                release.TrySetResult();
            }
        }

        private sealed class NoopStream : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class DelegateHandler(Func<DirectoryChangeEvent, CancellationToken, Task> handle) : IFilterHandler
        {
            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => handle(change, ct);
        }

        private sealed class Factory(Func<FilterOptions, IFilterHandler> create) : IFilterHandlerFactory
        {
            public IFilterHandler Create(FilterOptions filter) => create(filter);
        }

        private sealed class DisposableHandler : IFilterHandler, IDisposable
        {
            public bool Disposed { get; private set; }

            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => Task.CompletedTask;

            public void Dispose() => this.Disposed = true;
        }
    }
}