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
            Directory.Delete(_dir, recursive: true);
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
    public async Task Filters_that_would_share_a_spool_folder_are_refused()
    {
        var options = new BerylliumOptions
        {
            Host = "localhost",
            PendingEventsDirectory = _dir,
            Filters = [new() { Name = "hr:users", BaseDn = "o=x" }, new() { Name = "hr_users", BaseDn = "o=x" }],
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Monitor(options, new Factory(_ => new DisposableHandler())).RunAsync(TestContext.Current.CancellationToken));

        Assert.Contains("would share the pending-events folder hr_users", ex.Message);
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
        Assert.Equal(counts, FilterWorker.CountsAgainstEvent(new LdapException("x", code, null)));

    [Fact]
    public void Other_exceptions_count_against_the_event_but_IO_errors_do_not()
    {
        Assert.True(FilterWorker.CountsAgainstEvent(new InvalidOperationException()));
        Assert.False(FilterWorker.CountsAgainstEvent(new IOException()));
        Assert.False(FilterWorker.CountsAgainstEvent(new System.Net.Sockets.SocketException()));
    }

    [Fact]
    public async Task Stopping_the_monitor_drains_buffered_events_and_lets_workers_finish()
    {
        var options = new BerylliumOptions
        {
            Host = "localhost",
            PersistPendingEvents = false,
            Filters = [new() { Name = "users", BaseDn = "ou=users,o=x" }],
        };
        var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = new List<(string Dn, bool WasCancelled)>();
        var handler = new DelegateHandler(async (change, ct) =>
        {
            if (change.Dn.StartsWith("cn=first", StringComparison.Ordinal))
            {
                enteredFirst.TrySetResult();
                await allowFirstToFinish.Task;
            }
            lock (handled)
                handled.Add((change.Dn, ct.IsCancellationRequested));
        });

        using var stop = new CancellationTokenSource();
        var monitor = new EventMonitor(options,
            new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance),
            new Factory(_ => handler), NullLogger<EventMonitor>.Instance)
        {
            ConnectReader = _ => Task.FromResult<LdapConnection?>(null),
            StartStream = (writer, _) =>
            {
                // Write two events up front: once the first enters the handler, the second sits queued/buffered.
                writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=first,ou=users,o=x"));
                writer.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=second,ou=users,o=x"));
                return Task.FromResult<IAsyncDisposable>(new NoopStream());
            },
        };

        var run = monitor.RunAsync(stop.Token);
        await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Request shutdown while the first event is still mid-handler; its token must NOT be cancelled immediately.
        await stop.CancelAsync();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        allowFirstToFinish.TrySetResult();

        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal([("cn=first,ou=users,o=x", false), ("cn=second,ou=users,o=x", false)], handled);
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
                if (n == 1) return Task.FromResult<LdapConnection?>(null);
                if (n == 2) return Task.FromResult<LdapConnection?>(new LdapConnection());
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
