using System.Diagnostics;
using System.Threading.Channels;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Beryllium.Tests
{
    /// <summary>The monitor's sessions: reading the stream, reconnecting and stopping. The stream is a stand-in; nothing here reaches a server.</summary>
    public sealed class EventMonitorTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-monitor-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(this._dir))
            {
                Directory.Delete(this._dir, recursive: true);
            }
        }

        /// <summary>Stops the monitor when the test failed before it did, so that pending.db is closed and its folder can be deleted.</summary>
        private sealed class Stopping(CancellationTokenSource stop, Task run) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                await stop.CancelAsync();
                _ = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5))); // throws nothing, which would hide the test's own error
            }
        }

        [Fact]
        public async Task Stopping_the_service_cancels_a_retrying_handler_at_once_and_keeps_events_on_disk()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PendingEventsDirectory = this._dir,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } }],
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
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance)
            {
                StartStream = (writer, _) =>
                {
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=first,ou=users,o=x"));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=second,ou=users,o=x"));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await using Stopping stopping = new(stop, run);
            await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Shutdown took {sw.Elapsed}, expected immediate cancellation.");

            // Both the in-flight event and the buffered second event remain on disk for the next run.
            using SpoolStore store = new(this._dir, NullLogger.Instance);
            EventSpool spool = store.For("users");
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
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } }],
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
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance)
            {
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
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } }],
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
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance)
            {
                CancelTimeout = TimeSpan.FromMilliseconds(200),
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
            await using Stopping stopping = new(stop, run);
            await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            first!.TryComplete(); // the stream drops while the handler is busy
            await bothDone.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await Task.Delay(200, TestContext.Current.CancellationToken); // a replay would show up here
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal([("cn=first,ou=users,o=x", false, false), ("cn=second,ou=users,o=x", false, false)], handled);
        }

        [Fact]
        public async Task The_filters_are_disposed_together_so_that_slow_ones_do_not_add_up()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "one", Filter = { BaseDn = "ou=a,o=x" } }, new() { Name = "two", Filter = { BaseDn = "ou=b,o=x" } }],
            };
            using CancellationTokenSource stop = new();
            MeetingHandler handler = new(); // both filters': the first disposal ends only once the second has begun
            EventMonitor monitor = new(options, new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance)
            {
                StartStream = static (_, _) => Task.FromResult<IAsyncDisposable>(new NoopStream()),
            };
            Task run = monitor.RunAsync(stop.Token);
            await monitor.Ready.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            await stop.CancelAsync();

            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        private sealed class MeetingHandler : IFilterHandler
        {
            private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _disposing;

            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.CompletedTask;

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Increment(ref this._disposing) == 2)
                {
                    this._both.SetResult();
                }
                await this._both.Task;
            }
        }

        [Fact]
        public async Task A_worker_stuck_at_shutdown_is_reported_in_its_filters_trace_file()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "stuck", Filter = { BaseDn = "ou=a,o=x" } }],
            };
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler handler = new(async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task; // ignores its cancellation token
            });
            RecordingLogger<EventMonitor> logger = new();
            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new DelegateHandlerFactory(handler), logger)
            {
                CancelTimeout = TimeSpan.FromMilliseconds(100),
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

            List<LogLine> lines = logger.Lines;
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
                Drivers = [new() { Name = "stuck", Filter = { BaseDn = "ou=a,o=x" } }, new() { Name = "other", Filter = { BaseDn = "ou=b,o=x" } }],
            };
            TaskCompletionSource enteredStuck = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource otherHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandlerFactory factory = new(f => f.Name == "stuck"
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
                CancelTimeout = TimeSpan.FromMilliseconds(100),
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
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } }, new() { Name = "people", Filter = { BaseDn = "o=x" } }],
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
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance)
            {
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
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" }, Workers = workers }],
            };
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler handler = new((_, _) =>
            {
                entered.TrySetResult();
                _ = release.Task.Wait(TimeSpan.FromSeconds(30), CancellationToken.None); // ignores its cancellation token
                return Task.CompletedTask;
            });

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance)
            {
                CancelTimeout = TimeSpan.FromMilliseconds(500),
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
                release.SetResult();
            }
        }

        [Fact]
        public async Task The_monitor_reports_its_stream_queues_and_pending_events()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PendingEventsDirectory = this._dir,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } }],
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
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance, metrics)
            {
                StartStream = (writer, _) =>
                {
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=first,ou=users,o=x"));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=second,ou=users,o=x"));
                    writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=other,ou=groups,o=x"));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await using Stopping stopping = new(stop, run);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // The handler may be entered before the reader has read the other events and the second one is saved and queued.
            await TaskWait.UntilAsync(() => capture.Sum("beryllium.stream.events") == 3
                && capture.Value("beryllium.delivery.queue.depth", "filter", "users") == 1);
            Assert.Equal(1, capture.Value("beryllium.stream.connected"));
            Assert.Equal(3, capture.Sum("beryllium.stream.events")); // read, whether or not a filter wants them
            Assert.Equal(1, capture.Sum("beryllium.stream.sessions"));
            Assert.Equal(1, capture.Value("beryllium.delivery.queue.depth", "filter", "users")); // the second waits behind the first
            await TaskWait.UntilAsync(() => capture.Value("beryllium.spool.pending", "filter", "users") == 2); // read every few seconds only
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
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", Attributes = ["mail"] }, ChangeTypes = ChangeTypes.Delete | ChangeTypes.Modify }],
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
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance)
            {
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
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } }],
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
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance, time: time)
            {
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
        public async Task Password_value_events_with_options_or_OID_never_reach_a_handler()
        {
            const string jane = "cn=jane,ou=users,o=x";
            const string after = "cn=after,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                PasswordAttributes = ["2.5.4.35", "privateKey;binary"],
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } }],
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
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance)
            {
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
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } }],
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
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance, time: time)
            {
                CancelTimeout = TimeSpan.FromMinutes(5),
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

        /// <summary>Runs a monitor of <paramref name="options"/> on <paramref name="events"/> until a change to <paramref name="last"/> is handled.</summary>
        private static Task<List<DirectoryChangeEvent>> HandledAsync(BerylliumOptions options, string last, params EdirEvent[] events) =>
            HandledAsync(options, NullLogger<EventMonitor>.Instance, last, events);

        private static async Task<List<DirectoryChangeEvent>> HandledAsync(BerylliumOptions options, ILogger<EventMonitor> logger, string last, params EdirEvent[] events)
        {
            TaskCompletionSource lastHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<DirectoryChangeEvent> handled = [];
            DelegateHandler handler = new((change, _) =>
            {
                lock (handled)
                {
                    handled.Add(change);
                }
                if (change.Dn == last)
                {
                    lastHandled.TrySetResult();
                }
                return Task.CompletedTask;
            });

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new DelegateHandlerFactory(handler), logger)
            {
                StartStream = (writer, _) =>
                {
                    foreach (EdirEvent e in events)
                    {
                        writer.TryWrite(e);
                    }
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await lastHandled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            return handled;
        }

        [Fact]
        public async Task A_filter_with_object_classes_gets_only_events_that_name_one_of_them()
        {
            const string jane = "cn=jane,ou=users,o=x";
            const string after = "cn=after,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", ObjectClass = ["inetOrgPerson"] } }],
            };

            List<DirectoryChangeEvent> handled = await HandledAsync(options, after,
                new((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=printer,ou=users,o=x", ClassId: "device"),
                new((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: jane, ClassId: "inetOrgPerson"),
                new((int)EdirEventType.ChangePassword, 1, EdirEventDataType.GeneralEventData, Entry: jane), // names no class
                new((int)EdirEventType.DeleteEntry, 1, EdirEventDataType.EntryEventData, Entry: jane, ClassId: "inetOrgPerson"),
                new((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: after, ClassId: "inetOrgPerson"));

            Assert.Equal([(jane, DirectoryChangeType.Add), (jane, DirectoryChangeType.Delete), (after, DirectoryChangeType.Add)],
                handled.Select(static c => (c.Dn, c.ChangeType)));
        }

        private static EdirEvent Create(string dn, string objectClass = "") =>
            new((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: dn, ClassId: objectClass);

        private static EdirEvent Value(EdirEventType type, string dn, string attribute, string objectClass, string? perpetrator = null) =>
            new((int)type, 1, EdirEventDataType.ValueEventData, perpetrator, dn, objectClass, Attribute: attribute, Value: "x"u8.ToArray());

        [Fact]
        public async Task A_new_entrys_events_wait_for_the_event_that_names_its_class()
        {
            // As eDirectory 9 sends a creation: an empty class first, named from the second round of cn events on.
            const string jane = "cn=jane,ou=users,o=x";
            const string printer = "cn=printer,ou=users,o=x";
            const string after = "cn=after,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", ObjectClass = ["inetOrgPerson"], Attributes = ["mail", "sn"] } }],
            };

            List<DirectoryChangeEvent> handled = await HandledAsync(options, after,
                Create(printer),
                Create(jane),
                Value(EdirEventType.AddValue, printer, "mail", ""),
                Value(EdirEventType.AddValue, jane, "mail", ""),
                Value(EdirEventType.AddValue, jane, "cn", "Unknown"), // not the entry's own class: keeps waiting
                Value(EdirEventType.DeleteValue, "CN=Jane, OU=users,O=x", "cn", "inetOrgPerson"), // cn is not watched, but names the class
                Value(EdirEventType.AddValue, jane, "sn", "inetOrgPerson"),
                Value(EdirEventType.DeleteValue, printer, "cn", "device"),
                Create(after, "inetOrgPerson"));

            Assert.Equal([(jane, null), (jane, "mail"), (jane, "sn"), (after, null)],
                handled.Select(static c => (c.Dn, c.AttributeChanges.SingleOrDefault()?.Attribute)));
            Assert.All(handled, static c => Assert.Equal("inetOrgPerson", c.ObjectClass));
        }

        [Theory]
        [InlineData("cn", "cn=writer,o=x")] // made by the writer account
        [InlineData("privateKey", null)] // a password attribute
        [InlineData("modifiersName", null)] // on the ignore list
        public async Task An_event_that_is_never_reported_still_names_the_class(string attribute, string? perpetrator)
        {
            const string jane = "cn=jane,ou=users,o=x";
            const string after = "cn=after,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                IgnoredAttributes = ["modifiersName"],
                WriterAccount = new() { User = "cn=writer,o=x" },
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", ObjectClass = ["inetOrgPerson"] } }],
            };

            List<DirectoryChangeEvent> handled = await HandledAsync(options, after,
                Create(jane), Value(EdirEventType.AddValue, jane, attribute, "inetOrgPerson", perpetrator), Create(after, "inetOrgPerson"));

            Assert.Equal([jane, after], handled.Select(static c => c.Dn));
        }

        [Fact]
        public async Task What_is_held_for_a_new_entry_follows_its_rename()
        {
            const string jane = "cn=jane,ou=users,o=x";
            const string renamed = "cn=janet,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", ObjectClass = ["inetOrgPerson"] }, ChangeTypes = ChangeTypes.Add | ChangeTypes.ModDn }],
            };

            List<DirectoryChangeEvent> handled = await HandledAsync(options, renamed,
                Create(jane),
                new((int)EdirEventType.RenameEntry, 1, EdirEventDataType.EntryEventData, Entry: jane, NewDn: renamed, ClassId: ""),
                Value(EdirEventType.AddValue, renamed, "cn", "inetOrgPerson"));

            Assert.Equal([(jane, DirectoryChangeType.Add), (renamed, DirectoryChangeType.ModDn)], handled.Select(static c => (c.Dn, c.ChangeType)));
        }

        [Theory]
        [InlineData("device", false, false)] // listed by no filter
        [InlineData("GroupOfNames", false, true)] // listed by another filter
        [InlineData("device", true, true)] // a filter takes every class
        [InlineData("", false, true)] // not named (yet)
        public async Task An_event_of_a_class_no_filter_lists_is_skipped_before_anything_else(string objectClass, bool filterForEveryClass, bool looksAtIt)
        {
            const string after = "cn=after,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers =
                [
                    new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", ObjectClass = ["inetOrgPerson"] } },
                    new() { Name = "groups", Filter = { BaseDn = "ou=groups,o=x", ObjectClass = filterForEveryClass ? [] : ["groupOfNames"] } },
                ],
            };
            RecordingLogger<EventMonitor> logger = new();

            // The first check after the class: a name that is not an LDAP DN is warned about.
            await HandledAsync(options, logger, after, Create(@"\\TREE\x\thing", objectClass), Create(after, "inetOrgPerson"));

            Assert.Equal(looksAtIt, logger.Lines.Any(static l => l.ToString().Contains("not an LDAP DN", StringComparison.Ordinal)));
        }

        [Fact]
        public async Task An_event_of_a_class_no_filter_lists_still_ends_the_wait_for_a_new_entrys_class()
        {
            const string printer = "cn=printer,ou=users,o=x";
            const string after = "cn=after,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", ObjectClass = ["inetOrgPerson"] } }],
            };
            RecordingLogger<EventMonitor> logger = new();

            List<DirectoryChangeEvent> handled = await HandledAsync(options, logger, after,
                Create(printer), Value(EdirEventType.DeleteValue, printer, "cn", "device"), Create(after, "inetOrgPerson"));

            Assert.Equal(after, Assert.Single(handled).Dn);
            Assert.DoesNotContain(logger.Lines, static l => l.ToString().Contains("did not name the class", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_filter_without_object_classes_does_not_wait_for_the_class()
        {
            const string jane = "cn=jane,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "all", Filter = { BaseDn = "ou=users,o=x" } }],
            };

            List<DirectoryChangeEvent> handled = await HandledAsync(options, jane, Create(jane)); // the class is never named

            Assert.Equal(jane, Assert.Single(handled).Dn);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_new_entry_whose_class_is_never_named_is_delivered_after_a_while_or_when_the_stream_closes(bool streamCloses)
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", ObjectClass = ["inetOrgPerson"] } }],
            };
            WatchedTimeProvider time = new();
            TaskCompletionSource<DirectoryChangeEvent> handled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler handler = new((change, _) =>
            {
                handled.TrySetResult(change);
                return Task.CompletedTask;
            });
            ChannelWriter<EdirEvent>? stream = null;

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance, time: time)
            {
                StartStream = (writer, _) =>
                {
                    if (stream is null)
                    {
                        stream = writer;
                        writer.TryWrite(Create("cn=jane,ou=users,o=x"));
                    }
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await monitor.Ready.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await time.WaitForTimerAsync(UnnamedClassHold.HoldFor);
            time.Advance(UnnamedClassHold.HoldFor - TimeSpan.FromMilliseconds(1));
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.False(handled.Task.IsCompleted);

            if (streamCloses)
            {
                stream!.Complete();
            }
            else
            {
                time.Advance(TimeSpan.FromMilliseconds(1));
            }
            Assert.Equal("cn=jane,ou=users,o=x", (await handled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Dn);

            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task The_value_removals_on_the_old_DN_that_follow_a_move_are_not_reported()
        {
            const string old = "cn=jane,ou=a,ou=users,o=x";
            const string moved = "cn=jane,ou=b,ou=users,o=x";
            const string after = "cn=after,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", ObjectClass = ["inetOrgPerson"] } }],
            };

            List<DirectoryChangeEvent> handled = await HandledAsync(options, after,
                new((int)EdirEventType.MoveSourceEntry, 1, EdirEventDataType.EntryEventData, Entry: old, NewDn: moved, ClassId: "inetOrgPerson"),
                Value(EdirEventType.DeleteValue, old, "mail", "inetOrgPerson"),
                Value(EdirEventType.DeleteValue, old, "groupMembership", "inetOrgPerson"),
                Value(EdirEventType.DeleteValue, moved, "title", "inetOrgPerson"), // a real change of the moved entry
                Create(after, "inetOrgPerson"));

            Assert.Equal([(moved, DirectoryChangeType.ModDn, null), (moved, DirectoryChangeType.Modify, "title"), (after, DirectoryChangeType.Add, null)],
                handled.Select(static c => (c.Dn, c.ChangeType, c.AttributeChanges.SingleOrDefault()?.Attribute)));
        }

        [Fact]
        public async Task The_value_removals_that_follow_a_delete_are_not_reported()
        {
            const string jane = "cn=jane,ou=users,o=x";
            const string after = "cn=after,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } }],
            };

            List<DirectoryChangeEvent> handled = await HandledAsync(options, after,
                new((int)EdirEventType.DeleteEntry, 1, EdirEventDataType.EntryEventData, Entry: jane),
                new((int)EdirEventType.DeleteValue, 1, EdirEventDataType.ValueEventData, Entry: jane, Attribute: "mail", Value: "jane@x"u8.ToArray()),
                new((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: after));

            Assert.Equal([(jane, DirectoryChangeType.Delete), (after, DirectoryChangeType.Add)], handled.Select(static c => (c.Dn, c.ChangeType)));
        }

        [Fact]
        public async Task Events_left_by_the_last_run_are_handled_while_eDirectory_cannot_be_reached()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PendingEventsDirectory = this._dir,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } }],
            };
            using (SpoolStore store = new(this._dir, NullLogger.Instance))
            {
                EventSpool spool = store.For("users");
                spool.Add(PendingEvent.From(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData),
                    new ClassifiedEvent(DirectoryChangeType.Add, "cn=jane,ou=users,o=x", null, null), DateTimeOffset.UtcNow));
            }
            TaskCompletionSource<DirectoryChangeEvent> handled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler handler = new((change, _) =>
            {
                handled.TrySetResult(change);
                return Task.CompletedTask;
            });

            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new DelegateHandlerFactory(handler), NullLogger<EventMonitor>.Instance)
            {
                StartStream = static (_, _) => throw new IOException("server down"),
            };

            Task run = monitor.RunAsync(stop.Token);
            await using Stopping stopping = new(stop, run);
            DirectoryChangeEvent change = await handled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal("cn=jane,ou=users,o=x", change.Dn);
            Assert.True(change.Replayed);
        }

        [Fact]
        public async Task The_service_stops_while_an_entry_waits_for_its_class()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", ObjectClass = ["inetOrgPerson"] } }],
            };
            WatchedTimeProvider time = new();
            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new DelegateHandlerFactory(new DelegateHandler()), NullLogger<EventMonitor>.Instance, time: time)
            {
                StartStream = static (writer, _) =>
                {
                    writer.TryWrite(Create("cn=jane,ou=users,o=x"));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            // Started without the test's synchronization context, as by the host.
            Task run = Task.Run(() => monitor.RunAsync(stop.Token), TestContext.Current.CancellationToken);
            await time.WaitForTimerAsync(UnnamedClassHold.HoldFor);

            // The time stands still, so nothing here may wait for the held entry's time to run out.
            await Task.Run(stop.Cancel, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("cn=writer,o=x")]
        public async Task A_new_entry_renamed_before_its_class_is_named_keeps_its_events_in_order(string? renamedBy)
        {
            // The filter does not take renames, nor any change of the writer account; what is held still follows the entry.
            const string jane = "cn=jane,ou=users,o=x";
            const string janet = "cn=janet,ou=users,o=x";
            const string after = "cn=after,ou=users,o=x";
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                WriterAccount = new Credentials { User = "cn=writer,o=x" },
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", ObjectClass = ["inetOrgPerson"] }, ChangeTypes = ChangeTypes.Add | ChangeTypes.Modify }],
            };

            List<DirectoryChangeEvent> handled = await HandledAsync(options, after,
                Create(jane),
                new((int)EdirEventType.RenameEntry, 1, EdirEventDataType.EntryEventData, renamedBy, jane, "", NewDn: "cn=janet"),
                Value(EdirEventType.AddValue, janet, "mail", "inetOrgPerson"),
                Create(after, "inetOrgPerson"));

            Assert.Equal([(jane, DirectoryChangeType.Add), (janet, DirectoryChangeType.Modify), (after, DirectoryChangeType.Add)],
                handled.Select(static c => (c.Dn, c.ChangeType)));
            Assert.Equal("inetOrgPerson", handled[0].ObjectClass);
        }

        [Fact]
        public async Task Stopping_without_a_spool_also_warns_about_the_event_being_handled()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Drivers = [new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } }],
            };
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            RecordingLogger<EventMonitor> logger = new();
            using CancellationTokenSource stop = new();
            EventMonitor monitor = new(options,
                new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new DelegateHandlerFactory(new DelegateHandler(async (_, ct) =>
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                })), logger)
            {
                StartStream = static (writer, _) =>
                {
                    writer.TryWrite(Create("cn=jane,ou=users,o=x"));
                    return Task.FromResult<IAsyncDisposable>(new NoopStream());
                },
            };

            Task run = monitor.RunAsync(stop.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Contains(logger.Lines, static l => l.ToString().Contains("1 queued or unfinished events of users are dropped", StringComparison.Ordinal));
        }

        private sealed class NoopStream : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}