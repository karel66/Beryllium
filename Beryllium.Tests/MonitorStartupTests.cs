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

    private static EventMonitor Monitor(EDirectoryOptions options, IFilterHandlerFactory handlers) =>
        new(options, new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance),
            handlers, NullLogger<EventMonitor>.Instance);

    [Fact]
    public async Task Handlers_already_made_are_disposed_when_a_later_one_fails()
    {
        var first = new DisposableHandler();
        var options = new EDirectoryOptions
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
        var options = new EDirectoryOptions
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
        var options = new EDirectoryOptions { Host = "localhost" };
        var factory = new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            factory.CreateBoundConnectionAsync("cn=a1,ou=accounts,o=x", "", TestContext.Current.CancellationToken));
        Assert.Contains("No password configured for cn=a1,ou=accounts,o=x", ex.Message);

        var filter = new MonitoredSearch { Name = "users", ServiceAccountDn = "cn=a1,ou=accounts,o=x" };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            factory.CreateServiceAccountConnectionAsync(filter, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(LdapException.ServerDown, false)]
    [InlineData(LdapException.ConnectError, false)]
    [InlineData(LdapException.LdapTimeout, false)]
    [InlineData(LdapException.Other, true)]
    [InlineData(LdapException.Busy, true)]
    public void Only_failures_that_are_not_about_the_connection_count_against_an_event(int code, bool counts) =>
        Assert.Equal(counts, FilterWorker.CountsAgainstEvent(new LdapException("x", code, null)));

    [Fact]
    public void Other_exceptions_count_against_the_event() =>
        Assert.True(FilterWorker.CountsAgainstEvent(new InvalidOperationException()));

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
