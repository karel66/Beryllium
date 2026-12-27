using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests
{
    public sealed class FilterWorkerTests
    {
        private static readonly DriverOptions AllUsers = new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } };

        private static ClassifiedEvent Change(DirectoryChangeType type) =>
            new(type, "cn=a,ou=users,o=x", null,
                type == DirectoryChangeType.Modify ? new AttributeChange("mail", AttributeChangeKind.Removed, [], ["a@x"]) : null);

        [Fact]
        public void A_worker_that_never_started_joins_at_once()
        {
            using CancellationTokenSource session = new();
            using FilterWorker worker = new(AllUsers, new DelegateHandler(), NullLogger.Instance, session);
            worker.Complete();
            Assert.True(worker.Completion.Within(TimeSpan.Zero));
            Assert.False(worker.IsAlive);
        }

        [Fact]
        public void A_handler_timeout_is_logged_and_the_worker_carries_on()
        {
            using CancellationTokenSource session = new();
            Queue<Exception> failures = new([new TaskCanceledException("its own timeout")]);
            DelegateHandler handler = new((_, _) => failures.TryDequeue(out Exception? failure) ? throw failure : Task.CompletedTask);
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
            // The worker notes the fault before it starts to wait, so the clock may have to move on more than once.
            Assert.True(SpinWait.SpinUntil(() =>
            {
                time.Advance(FilterWorker.MaxFaultPause);
                return handler.Calls.Count == 2;
            }, TimeSpan.FromSeconds(5)));

            Assert.Equal(["cn=bad,ou=users,o=x", "cn=good,ou=users,o=x"], handler.Calls);
            Assert.True(worker.IsAlive);
            Assert.False(stop.IsCancellationRequested);
            await stop.CancelAsync();
            Assert.True(worker.Completion.Within(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task An_event_whose_handler_fails_because_of_a_stop_stays_on_disk()
        {
            string folder = Path.Combine(Path.GetTempPath(), "beryllium-worker-" + Guid.NewGuid().ToString("N"));
            try
            {
                using SpoolStore store = new(folder, NullLogger.Instance);
                EventSpool spool = store.For(AllUsers.Name);
                using CancellationTokenSource stop = new();
                DelegateHandler handler = new(async (_, _) =>
                {
                    await stop.CancelAsync();
                    throw new IOException("the connection was closed");
                });
                using FilterWorker worker = new(AllUsers, handler, NullLogger.Instance, stop, spool);
                worker.Start();
                worker.Post(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=a,ou=users,o=x"), Change(DirectoryChangeType.Add));

                await worker.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                spool.Flush();

                Assert.Equal(1, spool.Count);
                Assert.Null(worker.Fault);
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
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
    }
}