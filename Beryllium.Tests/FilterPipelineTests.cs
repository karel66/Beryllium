using System.Collections.Concurrent;

using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests
{
    /// <summary>A filter with several workers: events go to a lane by entry DN, so each entry keeps its order.</summary>
    public sealed class FilterPipelineTests : IDisposable
    {
        private static readonly DriverOptions Users = new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" }, Workers = 4 };

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-lanes-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(this._dir))
            {
                Directory.Delete(this._dir, recursive: true);
            }
        }

        private static EdirEvent ValueEvent(string dn, string value) =>
            new((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Perpetrator: "cn=admin,o=x",
                Entry: dn, ClassId: "inetOrgPerson", Timestamp: new EdirTimestamp(1_700_000_000, 1, 7),
                Attribute: "mail", Syntax: "1.3.6.1.4.1.1466.115.121.1.26", Value: System.Text.Encoding.UTF8.GetBytes(value));

        private static ClassifiedEvent Mail(string dn, string value) =>
            new(DirectoryChangeType.Modify, dn, null, new AttributeChange("mail", AttributeChangeKind.Added, [value], []));

        [Fact]
        public void An_event_dropped_by_a_stopping_worker_is_tagged_with_its_filter_not_the_lane()
        {
            // Lines are routed to the filter's trace file by the filter name; "users #2" matches no filter.
            using CancellationTokenSource session = new();
            RecordingLogger<EventMonitor> logger = new();
            using FilterWorker worker = new(Users, new DelegateHandler(), logger, session, lane: 1, lanes: 2);
            worker.Complete();

            worker.Post(ValueEvent("cn=a,ou=users,o=x", "1"), Mail("cn=a,ou=users,o=x", "1"));

            LogLine line = Assert.Single(logger.Lines, l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
            Assert.Contains("dropped", line.Message);
            Assert.Equal(Users.Name, line.Filter);
        }

        private static FilterPipeline Pipeline(IFilterHandler handler, CancellationTokenSource session, EventSpool? spool = null) =>
            new(Users, Pausable(handler), NullLogger.Instance, session, spool);

        /// <summary>The handler as the service gives it to a pipeline.</summary>
        private static PausableHandler Pausable(IFilterHandler handler, ILogger? logger = null) =>
            handler as PausableHandler ?? new(Users.Name, handler, logger ?? NullLogger.Instance) { EarlierTimeout = TimeSpan.FromMilliseconds(100) };

        /// <summary>Entries that land on different lanes, so the test does not depend on what the hash happens to pick.</summary>
        private static (string A, string B) DnsOnDifferentLanes()
        {
            string a = "cn=user0,ou=users,o=x";
            for (int i = 1; ; i++)
            {
                string b = $"cn=user{i},ou=users,o=x";
                if (FilterPipeline.LaneOf(b, Users.Workers) != FilterPipeline.LaneOf(a, Users.Workers))
                {
                    return (a, b);
                }
            }
        }

        private static void CompleteAndJoin(FilterPipeline pipeline)
        {
            pipeline.Complete();
            Assert.True(pipeline.Completion.Within(TimeSpan.FromSeconds(10)));
        }

        [Fact]
        public async Task A_handler_that_a_worker_is_still_inside_is_not_disposed()
        {
            using CancellationTokenSource stop = new();
            RecordingLogger<EventMonitor> logger = new();
            StuckHandler handler = new();
            FilterPipeline pipeline = new(Users, Pausable(handler, logger), logger, stop);
            pipeline.Start();
            pipeline.Post(ValueEvent("cn=a,ou=users,o=x", "1"), Mail("cn=a,ou=users,o=x", "1"));
            await handler.Inside.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            pipeline.Complete();
            await stop.CancelAsync(); // which the handler ignores

            await pipeline.DisposeAsync();
            Assert.False(handler.Disposed);
            Assert.Contains(logger.Lines, static l => l.Message.Contains("still in a call", StringComparison.Ordinal));

            handler.Release.SetResult();
            await pipeline.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await pipeline.DisposeAsync();
            Assert.True(handler.Disposed);
        }

        [Fact]
        public async Task A_handler_that_disposes_asynchronously_is_waited_for()
        {
            using CancellationTokenSource stop = new();
            AsyncDisposableHandler handler = new();

            await Pipeline(handler, stop).DisposeAsync();

            Assert.True(handler.Disposed);
        }

        [Fact]
        public async Task A_handler_that_fails_to_dispose_asynchronously_is_logged()
        {
            using CancellationTokenSource stop = new();
            RecordingLogger<EventMonitor> logger = new();

            await new FilterPipeline(Users, Pausable(new AsyncDisposableHandler { Error = new InvalidOperationException("dispose failed") }, logger), logger, stop).DisposeAsync();

            LogLine line = Assert.Single(logger.Lines);
            Assert.Equal(("dispose failed", Users.Name), (line.Exception?.Message, line.Filter));
        }

        private sealed class AsyncDisposableHandler : IFilterHandler
        {
            public Exception? Error { get; init; }

            public bool Disposed { get; private set; }

            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.CompletedTask;

            public async ValueTask DisposeAsync()
            {
                await Task.Yield();
                if (this.Error is not null)
                {
                    throw this.Error;
                }
                this.Disposed = true;
            }
        }

        /// <summary>Stays inside a call, whatever its token says, until released.</summary>
        [Fact]
        public async Task The_handler_in_use_is_disposed_although_a_worker_is_stuck_in_an_earlier_one()
        {
            using CancellationTokenSource stop = new();
            StuckHandler old = new();
            DisposableFilterHandler now = new();
            PausableHandler handler = new(Users.Name, old, NullLogger.Instance) { EarlierTimeout = TimeSpan.FromMilliseconds(100) };
            FilterPipeline pipeline = Pipeline(handler, stop);
            pipeline.Start();
            pipeline.Post(ValueEvent("cn=a,ou=users,o=x", "1"), Mail("cn=a,ou=users,o=x", "1"));
            await old.Inside.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(await handler.PauseAsync(TimeSpan.FromMilliseconds(50)));
            await handler.ResumeAsync(now);
            pipeline.Complete();
            await stop.CancelAsync();

            await pipeline.DisposeAsync();

            Assert.Equal((false, true), (old.Disposed, now.Disposed));
            old.Release.SetResult();
            await pipeline.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        private sealed class StuckHandler : IFilterHandler
        {
            public TaskCompletionSource Inside { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool Disposed { get; private set; }

            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
            {
                this.Inside.TrySetResult();
                return this.Release.Task;
            }

            public ValueTask DisposeAsync()
            {
                this.Disposed = true;
                return ValueTask.CompletedTask;
            }
        }

        [Fact]
        public void The_lane_depends_only_on_the_normalized_DN()
        {
            int lane = FilterPipeline.LaneOf("cn=Nicole,ou=Users,o=x", 4);
            Assert.InRange(lane, 0, 3);
            Assert.Equal(lane, FilterPipeline.LaneOf("CN=nicole, OU=users, O=X", 4));
            Assert.Equal(0, FilterPipeline.LaneOf("cn=nicole,ou=users,o=x", 1));
            // Many entries spread over all lanes.
            Assert.Equal(4, Enumerable.Range(0, 100).Select(i => FilterPipeline.LaneOf($"cn=u{i},ou=users,o=x", 4)).Distinct().Count());
        }

        [Fact]
        public async Task Changes_to_one_entry_stay_in_order_while_other_entries_run_in_parallel()
        {
            (string? a, string? b) = DnsOnDifferentLanes();
            using CountdownEvent bothInside = new(2);
            ConcurrentQueue<(string Dn, string Value)> handled = new();
            int inside = 0, maxInside = 0;
            DelegateHandler handler = new((change, _) =>
            {
                int now = Interlocked.Increment(ref inside);
                InterlockedMax(ref maxInside, now);
                if (change.AttributeChanges[0].AddedValues[0] == "1")
                {
                    bothInside.Signal();
                    bothInside.Wait(TimeSpan.FromSeconds(5), CancellationToken.None); // the first change of each entry waits for the other entry's
                }
                Thread.Sleep(5);
                handled.Enqueue((change.Dn, change.AttributeChanges[0].AddedValues[0]));
                Interlocked.Decrement(ref inside);
                return Task.CompletedTask;
            });

            using CancellationTokenSource session = new();
            FilterPipeline pipeline = Pipeline(handler, session);
            pipeline.Start();
            foreach (string value in new[] { "1", "2", "3", "4", "5" })
            {
                pipeline.Post(ValueEvent(a, value), Mail(a, value));
                pipeline.Post(ValueEvent(b, value), Mail(b, value));
            }
            CompleteAndJoin(pipeline);

            Assert.Equal(2, maxInside);
            Assert.Equal(["1", "2", "3", "4", "5"], handled.Where(h => h.Dn == a).Select(h => h.Value));
            Assert.Equal(["1", "2", "3", "4", "5"], handled.Where(h => h.Dn == b).Select(h => h.Value));
            await pipeline.DisposeAsync();
        }

        [Fact]
        public async Task Pending_events_are_replayed_on_their_entry_lane_in_saved_order()
        {
            (string? a, string? b) = DnsOnDifferentLanes();
            using (SpoolStore store = new(this._dir, NullLogger.Instance))
            {
                EventSpool spool = store.For("");
                // Saved by a session whose workers never ran.
                using CancellationTokenSource first = new();
                FilterPipeline pipeline = Pipeline(new DelegateHandler(), first, spool);
                pipeline.Post(ValueEvent(a, "1"), Mail(a, "1"));
                pipeline.Post(ValueEvent(b, "1"), Mail(b, "1"));
                pipeline.Post(ValueEvent(a, "2"), Mail(a, "2"));
                await pipeline.DisposeAsync();
            }

            using SpoolStore reopenedStore = new(this._dir, NullLogger.Instance);
            EventSpool reopened = reopenedStore.For("");
            ConcurrentQueue<(string Dn, string Value, bool Replayed)> handled = new();
            DelegateHandler handler = new((change, _) =>
            {
                handled.Enqueue((change.Dn, change.AttributeChanges[0].AddedValues[0], change.Replayed));
                return Task.CompletedTask;
            });
            using CancellationTokenSource next = new();
            FilterPipeline nextPipeline = Pipeline(handler, next, reopened);
            Assert.Equal(3, nextPipeline.RestorePending());
            // Each entry's events wait on its own lane.
            Assert.Equal(2, nextPipeline.Workers[FilterPipeline.LaneOf(a, Users.Workers)].Pending);
            Assert.Equal(1, nextPipeline.Workers[FilterPipeline.LaneOf(b, Users.Workers)].Pending);
            nextPipeline.Start();
            nextPipeline.Post(ValueEvent(a, "3"), Mail(a, "3"));
            CompleteAndJoin(nextPipeline);

            Assert.Equal(["1", "2", "3"], handled.Where(h => h.Dn == a).Select(h => h.Value));
            Assert.Equal([true, true, false], handled.Where(h => h.Dn == a).Select(h => h.Replayed));
            Assert.Equal(0, reopened.Count);
            await nextPipeline.DisposeAsync();
        }

        [Theory]
        [InlineData("inetOrgPerson", true)]
        [InlineData("INETORGPERSON", true)]
        [InlineData("Person", true)]
        [InlineData("groupOfNames", false)]
        [InlineData("", false)]
        [InlineData(null, false)] // a ChangePassword event names no class
        public void Only_events_naming_one_of_the_filters_object_classes_are_taken(string? objectClass, bool taken)
        {
            const string dn = "cn=a,ou=users,o=x";
            DriverOptions driver = new() { Name = "users", Filter = { BaseDn = "ou=users,o=x", ObjectClass = ["inetOrgPerson", "Person"] } };
            using CancellationTokenSource session = new();

            Assert.Equal(taken, new FilterPipeline(driver, Pausable(new DelegateHandler()), NullLogger.Instance, session).Accepts(Mail(dn, "1"), objectClass));
            Assert.True(Pipeline(new DelegateHandler(), session).Accepts(Mail(dn, "1"), objectClass)); // no classes: every entry
        }

        [Theory]
        [InlineData(0)]
        [InlineData(33)]
        public void Workers_outside_1_to_32_are_refused(int workers)
        {
            DriverOptions driver = new() { Name = "users", Filter = { BaseDn = "o=x" }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class, Workers = workers };
            string problem = Assert.Single(driver.Problems(0, new HandlerAssemblyLoader()));
            Assert.Equal($"Beryllium:Drivers:0:Workers (driver \"users\"): {workers} is not between 1 and 32.", problem);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(32)]
        public void Workers_from_1_to_32_are_accepted(int workers) =>
            Assert.Empty(new DriverOptions { Name = "users", Filter = { BaseDn = "o=x" }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class, Workers = workers }.Problems(0, new HandlerAssemblyLoader()));

        private static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
            {
            }
        }
    }
}