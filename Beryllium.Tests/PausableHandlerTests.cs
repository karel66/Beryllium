using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;
using Beryllium.Tests.Doubles;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests
{
    /// <summary>A driver's handler can be taken away and replaced while its workers run, without losing or reordering an event.</summary>
    public sealed class PausableHandlerTests : IDisposable
    {
        private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);
        private static readonly DriverOptions Driver = new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } };

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-pause-" + Guid.NewGuid().ToString("N"));

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        public void Dispose()
        {
            if (Directory.Exists(this._dir))
            {
                Directory.Delete(this._dir, recursive: true);
            }
        }

        private static DirectoryChangeEvent Change(string cn = "a") =>
            new("users", DirectoryChangeType.Add, $"cn={cn},ou=users,o=x", null, DateTimeOffset.UtcNow, []) { DeliveryId = Guid.NewGuid() };

        private static PendingEvent Event(string cn) =>
            PendingEvent.From(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: $"cn={cn},ou=users,o=x"),
                new ClassifiedEvent(DirectoryChangeType.Add, $"cn={cn},ou=users,o=x", null, null), DateTimeOffset.UtcNow);

        private static PausableHandler Pausable(IDriverHandler handler, ILogger? logger = null) => new("users", handler, logger ?? NullLogger.Instance);

        [Fact]
        public async Task A_call_during_a_pause_waits_for_the_new_handler()
        {
            DelegateHandler old = new();
            DelegateHandler now = new();
            PausableHandler handler = Pausable(old);
            Assert.True(await handler.PauseAsync(Soon));

            Task call = handler.HandleAsync(Change(), Ct);
            await Task.Delay(50, Ct);
            Assert.False(call.IsCompleted);
            await handler.ResumeAsync(now);
            await call.WaitAsync(Soon, Ct);

            Assert.Equal((0, 1), (old.Calls, now.Calls));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_call_after_the_end_is_refused_also_when_the_handler_was_replaced_before(bool cancelled)
        {
            PausableHandler handler = Pausable(new DelegateHandler());
            Assert.True(await handler.PauseAsync(Soon));
            await handler.ResumeAsync(new DelegateHandler());
            await handler.DisposeAsync();

            // On another thread, since it would never return if it kept looking for a handler.
            Task call = Task.Run(() => handler.HandleAsync(Change(), new CancellationToken(cancelled)), Ct);
            Exception? ex = await Record.ExceptionAsync(() => call.WaitAsync(Soon, Ct));

            Assert.IsType(cancelled ? typeof(OperationCanceledException) : typeof(ObjectDisposedException), ex);
        }

        [Fact]
        public async Task A_call_cut_off_by_a_pause_is_made_again_with_the_new_handler()
        {
            BlockingHandler old = new();
            CapturingHandler now = new();
            PausableHandler handler = Pausable(old);
            DirectoryChangeEvent change = Change();
            Task call = handler.HandleAsync(change, Ct);
            Assert.True(old.Entered.Wait(Soon, Ct));

            Assert.True(await handler.PauseAsync(Soon));
            await handler.ResumeAsync(now);
            await call.WaitAsync(Soon, Ct);

            Assert.Equal(change with { Replayed = true }, Assert.Single(now.Received));
        }

        [Fact]
        public async Task The_old_handler_is_disposed_and_one_that_fails_at_it_does_not_stop_the_pause()
        {
            DisposableDriverHandler old = new();
            Assert.True(await Pausable(old).PauseAsync(Soon));
            Assert.True(old.Disposed);

            RecordingLogger<PausableHandler> log = new();
            Assert.True(await Pausable(new ThrowingDisposeHandler(), log).PauseAsync(Soon));
            Assert.Contains(log.Lines, static l => l.Level == LogLevel.Error);
        }

        [Fact]
        public async Task An_exception_of_the_handlers_own_after_the_cancellation_does_not_drop_the_event()
        {
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ScriptedHandler plugin = new(async (_, ct) =>
            {
                entered.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    throw new InvalidOperationException("the connection was closed");
                }
                return null;
            });
            CapturingHandler now = new();
            PausableHandler handler = Pausable(new PluginDriverHandler(Driver, plugin, new BerylliumOptions(), NullLogger<PluginDriverHandler>.Instance));
            Task call = handler.HandleAsync(Change(), Ct);
            await entered.Task.WaitAsync(Soon, Ct);

            Assert.True(await handler.PauseAsync(Soon));
            await handler.ResumeAsync(now);
            await call.WaitAsync(Soon, Ct);

            _ = Assert.Single(now.Received);
        }

        [Fact]
        public async Task An_exception_without_a_pause_comes_through()
        {
            PausableHandler handler = Pausable(new DelegateHandler(static (_, _) => throw new InvalidOperationException("its own")));

            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(Change(), Ct));

            Assert.Equal("its own", ex.Message);
        }

        [Fact]
        public async Task A_call_that_ends_well_in_spite_of_the_pause_is_not_made_again()
        {
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DelegateHandler now = new();
            PausableHandler handler = Pausable(new DelegateHandler((_, _) =>
            {
                entered.SetResult();
                return finish.Task;
            }));
            Task call = handler.HandleAsync(Change(), Ct);
            await entered.Task.WaitAsync(Soon, Ct);

            Task<bool> pause = handler.PauseAsync(Soon);
            finish.SetResult();
            Assert.True(await pause);
            await call.WaitAsync(Soon, Ct); // done: it does not wait for the resume
            await handler.ResumeAsync(now);

            Assert.Equal(0, now.Calls);
        }

        [Fact]
        public async Task A_handler_that_ignores_the_pause_is_reported_and_disposed_when_it_returns()
        {
            StubbornHandler old = new();
            DelegateHandler now = new();
            PausableHandler handler = Pausable(old);
            Task call = handler.HandleAsync(Change(), Ct);
            await old.Entered.Task.WaitAsync(Soon, Ct);

            Assert.False(await handler.PauseAsync(TimeSpan.FromMilliseconds(50)));
            Assert.False(await handler.PauseAsync(TimeSpan.FromMilliseconds(50))); // asked again: still in its call
            await handler.ResumeAsync(now);
            await handler.HandleAsync(Change("b"), Ct); // another worker's event
            Assert.False(old.Disposed);
            Assert.False(call.IsCompleted);
            Assert.Equal(1, now.Calls); // the first event is still with the old handler only

            old.Finish.SetResult();
            await call.WaitAsync(Soon, Ct);
            Assert.True(await handler.PauseAsync(Soon));
            Assert.True(old.Disposed);
        }

        [Fact]
        public async Task A_stop_during_a_pause_ends_the_wait_and_keeps_the_event()
        {
            using SpoolStore store = new(this._dir, NullLogger.Instance);
            EventSpool spool = store.For("users");
            using CancellationTokenSource stop = new();
            PausableHandler handler = Pausable(new BlockingHandler());
            using DriverWorker worker = new(Driver, handler, NullLogger.Instance, stop, spool);
            worker.Start();
            Assert.True(await handler.PauseAsync(Soon));
            worker.Post(Event("a"));
            await TaskWait.UntilAsync(() => worker.InFlight == 1);

            await stop.CancelAsync();

            Assert.True(worker.Completion.Within(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, spool.Count);
        }

        [Fact]
        public async Task Events_queued_during_a_pause_are_delivered_in_order_after_the_interrupted_one()
        {
            using CancellationTokenSource stop = new();
            BlockingHandler old = new();
            CapturingHandler now = new();
            PausableHandler handler = Pausable(old);
            using DriverWorker worker = new(Driver, handler, NullLogger.Instance, stop); // no spool: in memory only
            worker.Start();
            worker.Post(Event("a"));
            Assert.True(old.Entered.Wait(Soon, Ct));

            Assert.True(await handler.PauseAsync(Soon));
            worker.Post(Event("b"));
            worker.Post(Event("c"));
            await handler.ResumeAsync(now);
            worker.Complete();

            Assert.True(worker.Completion.Within(Soon));
            Assert.Equal(["cn=a,ou=users,o=x", "cn=b,ou=users,o=x", "cn=c,ou=users,o=x"], now.Received.Select(static c => c.Dn));
            Assert.Equal([true, false, false], now.Received.Select(static c => c.Replayed));
        }

        [Fact]
        public async Task Resuming_after_disposal_disposes_the_new_handler()
        {
            DisposableDriverHandler old = new();
            DisposableDriverHandler now = new();
            PausableHandler handler = Pausable(old);

            await handler.DisposeAsync();
            await handler.ResumeAsync(now);

            Assert.True(old.Disposed);
            Assert.True(now.Disposed);
        }

        [Fact]
        public async Task A_replaced_handler_that_is_still_being_disposed_does_not_hold_up_a_stop()
        {
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            RecordingLogger<PausableHandler> log = new();
            DisposableDriverHandler now = new();
            PausableHandler handler = new("users", new HangingDisposeHandler(release.Task), log) { EarlierTimeout = TimeSpan.FromMilliseconds(100) };
            Assert.False(await handler.PauseAsync(TimeSpan.FromMilliseconds(100)));
            await handler.ResumeAsync(now);

            try
            {
                await handler.DisposeAsync().AsTask().WaitAsync(Soon, Ct);
            }
            finally
            {
                release.SetResult();
            }

            Assert.True(now.Disposed);
            Assert.Contains(log.Lines, static l => l.Level == LogLevel.Warning);
        }

        [Fact]
        public async Task A_worker_does_not_wait_for_the_disposal_of_the_handler_that_was_taken_from_it()
        {
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HangingDisposeHandler old = new(release.Task);
            CapturingHandler now = new();
            PausableHandler handler = Pausable(old);
            Task call = handler.HandleAsync(Change(), Ct);
            await old.Entered.Task.WaitAsync(Soon, Ct);

            try
            {
                Assert.False(await handler.PauseAsync(TimeSpan.FromMilliseconds(100))); // the call ended, the disposal did not
                await handler.ResumeAsync(now);
                await call.WaitAsync(Soon, Ct);
            }
            finally
            {
                release.SetResult();
            }

            _ = Assert.Single(now.Received);
            Assert.True(await handler.PauseAsync(Soon));
        }

        [Fact]
        public async Task A_stop_does_not_wait_for_a_worker_stuck_in_the_handler_in_use()
        {
            StubbornHandler old = new();
            PausableHandler handler = new("users", old, NullLogger.Instance) { EarlierTimeout = TimeSpan.FromMilliseconds(100) };
            Task call = handler.HandleAsync(Change(), Ct);
            await old.Entered.Task.WaitAsync(Soon, Ct);

            await handler.DisposeAsync().AsTask().WaitAsync(Soon, Ct);

            Assert.False(old.Disposed); // not under the call
            old.Finish.SetResult();
            await call.WaitAsync(Soon, Ct);
            await TaskWait.UntilAsync(() => old.Disposed);
            Assert.True(old.Disposed);
        }

        [Fact]
        public async Task An_error_of_a_cancelled_handler_is_logged_with_its_own_name()
        {
            TaskCompletionSource cancelling = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            RecordingLogger<PausableHandler> log = new();
            PausableHandler handler = Pausable(new DelegateHandler(async (change, ct) =>
            {
                _ = ct.Register(() =>
                {
                    cancelling.SetResult();
                    _ = release.Task.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
                    throw new InvalidOperationException("already closed");
                });
                registered.SetResult();
                await release.Task;
            }), log);
            Task call = handler.HandleAsync(Change(), Ct);
            try
            {
                await registered.Task.WaitAsync(Soon, Ct);

                Assert.False(await handler.PauseAsync(TimeSpan.FromMilliseconds(100)));
                await cancelling.Task.WaitAsync(Soon, Ct);
                await handler.ResumeAsync(new CapturingHandler());
            }
            finally
            {
                release.SetResult(); // else the callback holds its thread for 30 s
            }
            await call.WaitAsync(Soon, Ct);
            await TaskWait.UntilAsync(() => log.Lines.Count > 0);

            Assert.Contains($"{nameof(DelegateHandler)} failed while its calls were cancelled", Assert.Single(log.Lines).Message);
        }

        [Fact]
        public async Task The_log_names_the_handler_in_use_or_the_last_one()
        {
            PausableHandler handler = Pausable(new DelegateHandler());
            Assert.True(await handler.PauseAsync(Soon));
            Assert.Equal(nameof(DelegateHandler), handler.Name);

            await handler.ResumeAsync(new CapturingHandler());

            Assert.Equal(nameof(CapturingHandler), handler.Name);
        }

        /// <summary>Its call ends when it is cancelled, its disposal only with <paramref name="release"/>.</summary>
        private sealed class HangingDisposeHandler(Task release) : IDriverHandler
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
            {
                this.Entered.SetResult();
                return Task.Delay(Timeout.Infinite, ct);
            }

            public ValueTask DisposeAsync()
            {
                _ = release.Wait(TimeSpan.FromSeconds(30)); // holds its thread, as a Dispose can
                return ValueTask.CompletedTask;
            }
        }

        /// <summary>Does not look at its token.</summary>
        private sealed class StubbornHandler : IDriverHandler
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool Disposed { get; private set; }

            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
            {
                this.Entered.SetResult();
                return this.Finish.Task;
            }

            public ValueTask DisposeAsync()
            {
                this.Disposed = true;
                return ValueTask.CompletedTask;
            }
        }
    }
}