using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;

using Novell.Directory.Ldap;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Beryllium.Tests;

/// <summary>What happens before the monitor connects: handlers, spool folders and credentials. Nothing here reaches a server.</summary>
public sealed class MonitorStartupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-startup-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static EventMonitor Monitor(BerylliumOptions options, IFilterHandlerFactory handlers) =>
        new(options, new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance),
            handlers, NullLogger<EventMonitor>.Instance);

    [Fact]
    public async Task Handlers_already_made_are_disposed_when_a_later_one_fails()
    {
        var first = new DisposableHandler();
        var options = new BerylliumOptions
        {
            Host = "localhost",
            PersistPendingEvents = false,
            Filters = [new() { Name = "first", BaseDn = "o=x" }, new() { Name = "second", BaseDn = "o=x" }],
        };
        var factory = new Factory(f => f.Name == "first" ? first : throw new InvalidOperationException("second cannot be built"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Monitor(options, factory).RunAsync(TestContext.Current.CancellationToken));

        Assert.Equal("second cannot be built", ex.Message);
        Assert.True(first.Disposed);
    }

    [Fact]
    public async Task Filters_with_the_same_name_are_refused()
    {
        var options = new BerylliumOptions
        {
            Host = "localhost",
            PendingEventsDirectory = _dir,
            Filters = [new() { Name = "users", BaseDn = "o=x" }, new() { Name = "users", BaseDn = "ou=y,o=x" }],
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Monitor(options, new Factory(_ => new DisposableHandler())).RunAsync(TestContext.Current.CancellationToken));

        Assert.Contains("More than one filter is named \"users\"", ex.Message);
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task A_DN_without_a_password_is_never_bound_anonymously()
    {
        var options = new BerylliumOptions { Host = "localhost" };
        var factory = new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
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
        var options = new BerylliumOptions
        {
            Host = "localhost",
            PendingEventsDirectory = _dir,
            Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }],
        };
        var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (_, ct) =>
        {
            enteredFirst.TrySetResult();
            await Task.Delay(TimeSpan.FromMinutes(5), ct); // simulates RestHandler waiting on a down receiver
        });

        using var stop = new CancellationTokenSource();
        var monitor = new EventMonitor(options,
            new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance),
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

        var run = monitor.RunAsync(stop.Token);
        await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Shutdown took {sw.Elapsed}, expected immediate cancellation.");

        // Both the in-flight event and the buffered second event remain on disk for the next run.
        using var spool = new EventSpool(_dir, NullLogger.Instance, "users");
        Assert.Equal(["cn=first,ou=users,o=x", "cn=second,ou=users,o=x"], spool.Load().Select(e => e.Change.Dn));
    }

    [Fact]
    public async Task When_the_stream_closes_workers_finish_queued_events_without_cancellation()
    {
        var options = new BerylliumOptions
        {
            Host = "localhost",
            PersistPendingEvents = false,
            ReconnectDelaySeconds = 60,
            Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }],
        };
        var handled = new List<(string Dn, bool WasCancelled)>();
        var bothDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (change, ct) =>
        {
            await Task.Delay(50);
            lock (handled)
            {
                handled.Add((change.Dn, ct.IsCancellationRequested));
                if (handled.Count == 2)
                {
                    bothDone.TrySetResult();
                }
            }
        });

        using var stop = new CancellationTokenSource();
        var monitor = new EventMonitor(options,
            new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance),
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

        var run = monitor.RunAsync(stop.Token);
        await bothDone.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal([("cn=first,ou=users,o=x", false), ("cn=second,ou=users,o=x", false)], handled);

        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Changes_by_the_writer_account_reach_no_filter()
    {
        var options = new BerylliumOptions
        {
            Host = "localhost",
            PersistPendingEvents = false,
            ReconnectDelaySeconds = 60,
            WriterAccount = new Credentials { User = "cn=writer,o=x" },
            Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }, new() { Name = "people", BaseDn = "o=x" }],
        };
        var handled = new List<(string Filter, string Dn)>();
        var bothDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((change, _) =>
        {
            lock (handled)
            {
                handled.Add((change.SearchName, change.Dn));
                if (handled.Count == 2)
                {
                    bothDone.TrySetResult();
                }
            }
            return Task.CompletedTask;
        });

        using var stop = new CancellationTokenSource();
        var monitor = new EventMonitor(options,
            new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance),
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

        var run = monitor.RunAsync(stop.Token);
        await bothDone.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal([("people", "cn=made,ou=users,o=x"), ("users", "cn=made,ou=users,o=x")], handled.Order());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Stopping_the_service_during_a_drain_waits_only_the_cancel_timeout(int workers)
    {
        var options = new BerylliumOptions
        {
            Host = "localhost",
            PersistPendingEvents = false,
            ReconnectDelaySeconds = 60,
            Filters = [new() { Name = "users", BaseDn = "ou=users,o=x", Workers = workers }],
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim();
        var handler = new DelegateHandler((_, _) =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30)); // ignores its cancellation token
            return Task.CompletedTask;
        });

        using var stop = new CancellationTokenSource();
        var monitor = new EventMonitor(options,
            new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance),
            new Factory(_ => handler), NullLogger<EventMonitor>.Instance)
        {
            StopTimeout = TimeSpan.FromSeconds(30),
            CancelTimeout = TimeSpan.FromMilliseconds(500),
            ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
            StartStream = (writer, _) =>
            {
                writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=first,ou=users,o=x"));
                writer.TryComplete(); // the session ends on its own and starts draining
                return Task.FromResult<IAsyncDisposable>(new NoopStream());
            },
        };

        try
        {
            var run = Task.Run(() => monitor.RunAsync(stop.Token), TestContext.Current.CancellationToken); // the drain blocks the calling thread
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await Task.Delay(300, TestContext.Current.CancellationToken); // the drain is now waiting on the handler

            var sw = System.Diagnostics.Stopwatch.StartNew();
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
        var options = new BerylliumOptions
        {
            Host = "localhost",
            PersistPendingEvents = false,
            ReconnectDelaySeconds = 60,
            Filters =
            [
                new() { Name = "healthy", BaseDn = "ou=users,o=x" },
                new() { Name = "faulty", BaseDn = "ou=users,o=x", Filter = "(objectClass=Person)" },
            ],
        };
        var enteredHealthy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthyFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Threading.Channels.ChannelWriter<EdirEvent>? streamWriter = null;

        var factory = new Factory(f => f.Name == "healthy"
            ? new DelegateHandler(async (_, ct) =>
            {
                enteredHealthy.TrySetResult();
                await Task.Delay(150); // stays in flight while "faulty" fails and ends the session
                healthyFinished.TrySetResult(ct.IsCancellationRequested);
            })
            : new DisposableHandler());

        int readerCall = 0;
        using var stop = new CancellationTokenSource();
        var monitor = new EventMonitor(options,
            new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance),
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

        var run = monitor.RunAsync(stop.Token);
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
        var options = new BerylliumOptions
        {
            Host = "localhost",
            PendingEventsDirectory = _dir,
            Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }],
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct); // a receiver that does not answer
        });
        using var metrics = new BerylliumMetrics();
        using var capture = new MetricCapture(metrics);
        using var stop = new CancellationTokenSource();
        var monitor = new EventMonitor(options,
            new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance),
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

        var run = monitor.RunAsync(stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(1, capture.Value("beryllium.stream.connected"));
        Assert.Equal(3, capture.Sum("beryllium.stream.events")); // read, whether or not a filter wants them
        Assert.Equal(1, capture.Sum("beryllium.stream.sessions"));
        Assert.Equal(1, capture.Value("beryllium.delivery.queue.depth", "filter", "users")); // the second waits behind the first
        Assert.Equal(0, capture.Value("beryllium.check.queue.depth", "checker", "#1"));
        var deadline = DateTime.UtcNow.AddSeconds(10);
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

    private sealed class NoopStream : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelegateHandler(Func<DirectoryChangeEvent, CancellationToken, Task> handle) : IDirectoryChangeHandler
    {
        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => handle(change, ct);
    }

    private sealed class Factory(Func<MonitoredSearch, IDirectoryChangeHandler> create) : IFilterHandlerFactory
    {
        public IDirectoryChangeHandler Create(MonitoredSearch filter) => create(filter);
    }

    private sealed class DisposableHandler : IDirectoryChangeHandler, IDisposable
    {
        public bool Disposed { get; private set; }

        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => Task.CompletedTask;

        public void Dispose() => Disposed = true;
    }
}