using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests
{
    public sealed class FilterWorkerTests
    {
        private static readonly FilterOptions AllUsers = new() { Name = "users", BaseDn = "ou=users,o=x" };

        private static ClassifiedEvent Change(DirectoryChangeType type) =>
            new(type, "cn=a,ou=users,o=x", null,
                type == DirectoryChangeType.Modify ? new AttributeChange("mail", AttributeChangeKind.Removed, [], ["a@x"]) : null);

        [Theory]
        [InlineData(DirectoryChangeType.Modify, false)]
        [InlineData(DirectoryChangeType.Other, false)]
        [InlineData(DirectoryChangeType.Add, true)]
        [InlineData(DirectoryChangeType.ModDn, true)]
        [InlineData(DirectoryChangeType.PasswordChange, true)]
        public void Value_events_on_a_gone_entry_are_skipped(DirectoryChangeType type, bool reported) =>
            Assert.Equal(reported, FilterChecker.ShouldReport(Change(type), FilterCheckResult.Gone));

        [Fact]
        public void Filter_results_decide_the_rest()
        {
            Assert.True(FilterChecker.ShouldReport(Change(DirectoryChangeType.Modify), FilterCheckResult.Match));
            Assert.True(FilterChecker.ShouldReport(Change(DirectoryChangeType.Modify), FilterCheckResult.Unreadable));
            Assert.False(FilterChecker.ShouldReport(Change(DirectoryChangeType.Add), FilterCheckResult.NoMatch));
        }

        [Fact]
        public void A_worker_that_never_started_joins_at_once()
        {
            using CancellationTokenSource session = new();
            using FilterWorker worker = new(AllUsers, new ThrowingHandler(), NullLogger.Instance, session);
            worker.Complete();
            Assert.True(worker.Completion.Within(TimeSpan.Zero));
            Assert.False(worker.IsAlive);
        }

        [Fact]
        public void A_handler_timeout_is_logged_and_the_worker_carries_on()
        {
            using CancellationTokenSource session = new();
            ThrowingHandler handler = new();
            using FilterWorker worker = new(AllUsers, handler, NullLogger.Instance, session);
            EdirEvent e = new((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Entry: "cn=a,ou=users,o=x");
            worker.Start();
            worker.Post(e, Change(DirectoryChangeType.Add)); // handler throws TaskCanceledException
            worker.Post(e, Change(DirectoryChangeType.Add));
            worker.Complete();

            Assert.True(worker.Completion.Within(TimeSpan.FromSeconds(10)));
            Assert.Null(worker.Fault);
            Assert.False(session.IsCancellationRequested);
            Assert.Equal(2, handler.Calls);
        }

        [Fact]
        public async Task A_worker_that_fails_goes_on_with_its_next_event_after_a_pause()
        {
            using CancellationTokenSource stop = new();
            Microsoft.Extensions.Time.Testing.FakeTimeProvider time = new();
            BrokenHandler handler = new();
            using FilterWorker worker = new(AllUsers, handler, NullLogger.Instance, stop, time: time);
            worker.Start();
            worker.Post(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=bad,ou=users,o=x"), new ClassifiedEvent(DirectoryChangeType.Add, "cn=bad,ou=users,o=x", null, null));
            worker.Post(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=good,ou=users,o=x"), new ClassifiedEvent(DirectoryChangeType.Add, "cn=good,ou=users,o=x", null, null));

            Assert.True(SpinWait.SpinUntil(() => worker.Fault is not null, TimeSpan.FromSeconds(5)));
            Assert.Equal(["cn=bad,ou=users,o=x"], handler.Calls); // pausing, not spinning
            time.Advance(FilterWorker.MaxFaultPause);
            Assert.True(SpinWait.SpinUntil(() => handler.Calls.Count == 2, TimeSpan.FromSeconds(5)));

            Assert.Equal(["cn=bad,ou=users,o=x", "cn=good,ou=users,o=x"], handler.Calls);
            Assert.True(worker.IsAlive);
            Assert.False(stop.IsCancellationRequested);
            await stop.CancelAsync();
            Assert.True(worker.Completion.Within(TimeSpan.FromSeconds(5)));
        }

        /// <summary>Fails on cn=bad in a way the worker itself trips over: its error log line cannot name the handler.</summary>
        private sealed class BrokenHandler : Beryllium.Handlers.IFilterHandler
        {
            public List<string> Calls { get; } = [];

            public string Name => this.Calls.Count > 0 && this.Calls[^1].StartsWith("cn=bad", StringComparison.Ordinal)
                ? throw new InvalidOperationException("broken")
                : nameof(BrokenHandler);

            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
            {
                lock (this.Calls)
                {
                    this.Calls.Add(change.Dn);
                }
                return change.Dn.StartsWith("cn=bad", StringComparison.Ordinal) ? throw new IOException("down") : Task.CompletedTask;
            }
        }

        private sealed class ThrowingHandler : Beryllium.Handlers.IFilterHandler
        {
            public int Calls;

            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) =>
                ++this.Calls == 1 ? throw new TaskCanceledException("HTTP request timed out") : Task.CompletedTask;
        }
    }
}