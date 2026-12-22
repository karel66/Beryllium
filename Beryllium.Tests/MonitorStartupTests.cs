using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests
{
    /// <summary>What happens before the monitor connects: the filters' handlers and names. Nothing here reaches a server.</summary>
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
            DisposableFilterHandler first = new();
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PersistPendingEvents = false,
                Filters = [new() { Name = "first", BaseDn = "o=x" }, new() { Name = "second", BaseDn = "o=x" }],
            };
            DelegateHandlerFactory factory = new(f => f.Name == "first" ? first : throw new InvalidOperationException("second cannot be built"));

            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Monitor(options, factory).RunAsync(TestContext.Current.CancellationToken));

            Assert.Equal("second cannot be built", ex.Message);
            Assert.True(first.Disposed);
        }

        [Fact]
        public async Task A_failed_start_leaves_the_pending_events_folder_free()
        {
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PendingEventsDirectory = this._dir,
                Filters = [new() { Name = "first", BaseDn = "o=x" }],
            };
            DelegateHandlerFactory factory = new(_ => throw new InvalidOperationException("cannot be built"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => Monitor(options, factory).RunAsync(TestContext.Current.CancellationToken));

            using SpoolStore store = new(this._dir, NullLogger.Instance); // refused while the folder is locked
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
                Monitor(options, new DelegateHandlerFactory(new DisposableFilterHandler())).RunAsync(TestContext.Current.CancellationToken));

            Assert.Contains("More than one filter is named \"users\"", ex.Message);
            Assert.False(Directory.Exists(this._dir));
        }

        [Fact]
        public async Task A_handler_that_fails_to_dispose_keeps_neither_the_next_one_nor_the_spool_open()
        {
            DisposableFilterHandler second = new();
            BerylliumOptions options = new()
            {
                Host = "localhost",
                PendingEventsDirectory = this._dir,
                Filters = [new() { Name = "first", BaseDn = "o=x" }, new() { Name = "second", BaseDn = "o=x" }],
            };
            RecordingLogger<EventMonitor> logger = new();
            EventMonitor monitor = new(options, new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance),
                new DelegateHandlerFactory(f => f.Name == "first" ? new ThrowingDisposeHandler() : second), logger);

            await monitor.RunAsync(new CancellationToken(canceled: true));

            Assert.True(second.Disposed);
            LogLine error = Assert.Single(logger.Lines, static l => l.Exception?.Message == "dispose failed");
            Assert.Equal("first", error.Filter);
            using SpoolStore store = new(this._dir, NullLogger.Instance); // the folder is no longer locked
            EventSpool spool = store.For("first");
        }
    }
}