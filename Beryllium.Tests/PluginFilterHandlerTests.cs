using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using static Beryllium.Tests.Doubles.ScriptedHandler;

namespace Beryllium.Tests
{
    public sealed class PluginFilterHandlerTests
    {
        private static readonly DirectoryChangeEvent Change = new(
            "users", DirectoryChangeType.Modify, "cn=jane,ou=users,o=org", null,
            new DateTimeOffset(2026, 12, 12, 8, 0, 1, TimeSpan.Zero),
            [new AttributeChange("mail", AttributeChangeKind.Added, ["jane@xiam.local"], [])])
        {
            EventType = "AddValue",
            EventId = "1765526400.1.3",
            DeliveryId = Guid.Parse("6f1c2b3a-4d5e-4f60-8a7b-9c0d1e2f3a4b"),
        };

        private static DriverOptions Filter(int workers = 1) =>
            new() { Name = "users", Filter = { BaseDn = "o=org" }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class, Workers = workers };

        private static (PluginFilterHandler Handler, List<TimeSpan> Waits) Create(IDirectoryChangeHandler plugin,
            int maxRetryDelaySeconds = 300, BerylliumMetrics? metrics = null)
        {
            BerylliumOptions options = new() { Handlers = { MaxRetryDelaySeconds = maxRetryDelaySeconds } };
            List<TimeSpan> waits = [];
            PluginFilterHandler handler = new(Filter(), plugin, options, NullLogger<PluginFilterHandler>.Instance, metrics)
            {
                Delay = (wait, _) =>
                {
                    waits.Add(wait);
                    return Task.CompletedTask;
                },
            };
            handler.Gate.Time = new FakeTimeProvider(); // waits are exact: no time passes between opening and waiting
            handler.Gate.Random = () => 0.5; // no jitter (the factor is 1)
            return (handler, waits);
        }

        [Fact]
        public async Task The_change_is_handed_to_the_filters_handler()
        {
            List<DirectoryChangeEvent> seen = [];
            ScriptedHandler plugin = new((change, _) =>
            {
                seen.Add(change);
                return Task.FromResult<HandlerResponse?>(null);
            });
            (PluginFilterHandler handler, List<TimeSpan> waits) = Create(plugin);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Same(Change, Assert.Single(seen));
            Assert.Empty(waits);
        }

        [Fact]
        public async Task A_transient_failure_gets_the_event_again()
        {
            ScriptedHandler plugin = new(Throws(new TransientHandlerException("down")), Returns());
            (PluginFilterHandler handler, List<TimeSpan> waits) = Create(plugin);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(2, plugin.Calls);
            Assert.Equal([TimeSpan.FromSeconds(1)], waits);
            Assert.False(handler.Gate.IsOpen);
        }

        [Fact]
        public async Task The_wait_doubles_up_to_the_maximum()
        {
            Func<DirectoryChangeEvent, CancellationToken, Task<HandlerResponse?>> fail = Throws(new TransientHandlerException("down"));
            ScriptedHandler plugin = new(fail, fail, fail, fail, Returns());
            (PluginFilterHandler handler, List<TimeSpan> waits) = Create(plugin, maxRetryDelaySeconds: 3);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(5, plugin.Calls);
            Assert.Equal([1, 2, 3, 3], waits.Select(static w => w.TotalSeconds));
        }

        [Fact]
        public async Task Retry_after_is_followed()
        {
            ScriptedHandler plugin = new(Throws(new TransientHandlerException("slow down", TimeSpan.FromSeconds(7))), Returns());
            (PluginFilterHandler handler, List<TimeSpan> waits) = Create(plugin);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal([TimeSpan.FromSeconds(7 * 1.125)], waits); // never earlier than asked: jitter only adds (here 12.5 %)
        }

        [Fact]
        public async Task Retry_waits_and_call_duration_use_the_injected_clock()
        {
            FakeTimeProvider time = new();
            using BerylliumMetrics metrics = new(time);
            using MetricCapture capture = new(metrics);
            ScriptedHandler plugin = new(
                (_, _) =>
                {
                    time.Advance(TimeSpan.FromSeconds(2));
                    throw new TransientHandlerException("busy", TimeSpan.FromSeconds(20));
                },
                (_, _) =>
                {
                    time.Advance(TimeSpan.FromSeconds(3));
                    return Task.FromResult<HandlerResponse?>(null);
                });
            PluginFilterHandler handler = new(Filter(), plugin, new BerylliumOptions(), NullLogger<PluginFilterHandler>.Instance, metrics, time: time);
            handler.Gate.Random = () => 0.0; // exact 20 s retry wait

            Task handle = handler.HandleAsync(Change, TestContext.Current.CancellationToken);
            Assert.False(handle.IsCompleted);
            time.Advance(TimeSpan.FromSeconds(20));
            await handle.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

            Assert.Equal([2, 3], capture.Recorded("beryllium.handler.duration").Select(static m => m.Value));
        }

        [Theory]
        [InlineData(0.0, 0.75)]
        [InlineData(0.5, 1.0)]
        [InlineData(0.999, 1.2495)]
        public void Backoff_waits_are_randomized_by_a_quarter(double random, double factor)
        {
            RetryGate gate = new(TimeSpan.FromSeconds(300)) { Random = () => random };

            Assert.Equal(TimeSpan.FromSeconds(8 * factor), gate.Jittered(TimeSpan.FromSeconds(8), null));
            Assert.Equal(TimeSpan.FromSeconds(300), new RetryGate(TimeSpan.FromSeconds(300)) { Random = () => 0.999 }
                .Jittered(TimeSpan.FromSeconds(300), null)); // never above the maximum
        }

        [Theory]
        [InlineData(0.0, 20)]
        [InlineData(0.5, 22.5)]
        public void Retry_after_waits_are_never_earlier_than_asked(double random, double seconds)
        {
            RetryGate gate = new(TimeSpan.FromSeconds(300)) { Random = () => random };

            Assert.Equal(TimeSpan.FromSeconds(seconds), gate.Jittered(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20)));
            // 290 plus jitter would pass the maximum: the wait is what was asked.
            Assert.Equal(TimeSpan.FromSeconds(290), gate.Jittered(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(290)));
            Assert.Equal(TimeSpan.FromSeconds(300), gate.Jittered(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1))); // capped
        }

        [Fact]
        public async Task Workers_of_a_filter_wait_together_while_one_probes_the_handler()
        {
            const int workers = 4;
            TaskCompletionSource firstWave = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            ScriptedHandler plugin = new(async (_, ct) =>
            {
                int call = Interlocked.Increment(ref calls);
                if (call <= workers)
                {
                    if (call == workers)
                    {
                        firstWave.TrySetResult();
                    }
                    await firstWave.Task.WaitAsync(ct); // all four are under way before any fails
                    throw new TransientHandlerException("down");
                }
                await Task.Yield();
                return call == workers + 1 ? throw new TransientHandlerException("still down") : null;
            });
            System.Collections.Concurrent.ConcurrentQueue<TimeSpan> waits = new();
            PluginFilterHandler handler = new(Filter(workers), plugin, new BerylliumOptions(), NullLogger<PluginFilterHandler>.Instance)
            {
                Delay = async (wait, _) =>
                {
                    waits.Enqueue(wait);
                    await Task.Yield();
                },
            };
            handler.Gate.Time = new FakeTimeProvider();
            handler.Gate.Random = () => 0.5;

            await Task.WhenAll(Enumerable.Range(0, workers).Select(i => Task.Run(() =>
                handler.HandleAsync(Change with { Dn = $"cn=u{i},o=org" }, TestContext.Current.CancellationToken))));

            // 4 in the first wave, one failed probe, one probe that gets through, then the other 3.
            Assert.Equal(workers + 2 + (workers - 1), calls);
            Assert.False(handler.Gate.IsOpen);
            // The wave opened the gate once (1 s), not four times; the failed probe doubled it (2 s).
            Assert.Equal([1.0, 2.0], waits.Select(static w => w.TotalSeconds).Distinct().Order());
        }

        [Fact]
        public async Task While_the_gate_is_open_no_worker_calls_until_the_probe_gets_through()
        {
            FakeTimeProvider clock = new();
            RetryGate gate = new(TimeSpan.FromSeconds(300)) { Time = clock, Random = () => 0.5 };
            CancellationToken ct = TestContext.Current.CancellationToken;
            Task RealDelay(TimeSpan wait, CancellationToken token) => Task.Delay(wait, clock, token);

            RetryGate.Pass first = await gate.EnterAsync(RealDelay, ct);
            Assert.Equal(TimeSpan.FromSeconds(1), gate.Failed(first, null));
            Assert.Equal(TimeSpan.FromSeconds(1), gate.Failed(first, null)); // a second report of the same wave does not double it

            Task<RetryGate.Pass> a = gate.EnterAsync(RealDelay, ct);
            Task<RetryGate.Pass> b = gate.EnterAsync(RealDelay, ct);
            await Task.Delay(50, ct);
            Assert.False(a.IsCompleted || b.IsCompleted);

            clock.Advance(TimeSpan.FromSeconds(1));
            RetryGate.Pass probe = await Task.WhenAny(a, b).Unwrap();
            Assert.True(probe.IsProbe);
            Task<RetryGate.Pass> other = a.IsCompleted && (await a).IsProbe ? b : a;
            await Task.Delay(50, ct);
            Assert.False(other.IsCompleted); // waits for the probe's outcome

            Assert.True(gate.Succeeded());
            Assert.False((await other.WaitAsync(TimeSpan.FromSeconds(5), ct)).IsProbe);
        }

        [Fact]
        public async Task A_worker_that_need_not_wait_any_longer_leaves_no_timer_behind()
        {
            RetryGate gate = new(TimeSpan.FromSeconds(300)) { Time = new FakeTimeProvider(), Random = () => 0.5 };
            CancellationToken ct = TestContext.Current.CancellationToken;
            CancellationToken ofTheWait = default;
            Task Forever(TimeSpan wait, CancellationToken token)
            {
                ofTheWait = token;
                return Task.Delay(Timeout.Infinite, token);
            }
            _ = gate.Failed(await gate.EnterAsync(Forever, ct), null);
            Task<RetryGate.Pass> waiting = gate.EnterAsync(Forever, ct);

            Assert.True(gate.Succeeded());

            Assert.False((await waiting.WaitAsync(TimeSpan.FromSeconds(5), ct)).IsProbe);
            Assert.True(ofTheWait.IsCancellationRequested);
        }

        [Fact]
        public async Task A_longer_retry_after_from_the_same_wave_makes_the_wait_longer()
        {
            FakeTimeProvider clock = new();
            RetryGate gate = new(TimeSpan.FromSeconds(300)) { Time = clock, Random = () => 0 };
            CancellationToken ct = TestContext.Current.CancellationToken;
            static Task Instant(TimeSpan wait, CancellationToken token) => Task.CompletedTask;
            RetryGate.Pass first = await gate.EnterAsync(Instant, ct);
            RetryGate.Pass second = await gate.EnterAsync(Instant, ct); // both sent while the gate was closed

            Assert.Equal(TimeSpan.FromSeconds(0.75), gate.Failed(first, null)); // 1 s less 25 %
            Assert.Equal(TimeSpan.FromSeconds(30), gate.Failed(second, TimeSpan.FromSeconds(30)));
            Assert.Equal(TimeSpan.FromSeconds(30), gate.Failed(first, TimeSpan.FromSeconds(5))); // a shorter one changes nothing

            Task<RetryGate.Pass> waiting = gate.EnterAsync((wait, token) => Task.Delay(wait, clock, token), ct);
            clock.Advance(TimeSpan.FromSeconds(29));
            await Task.Delay(50, ct);
            Assert.False(waiting.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True((await waiting.WaitAsync(TimeSpan.FromSeconds(5), ct)).IsProbe);
        }

        [Fact]
        public async Task A_probe_that_is_stopped_hands_over_to_another_worker()
        {
            RetryGate gate = new(TimeSpan.FromSeconds(300)) { Time = new FakeTimeProvider(), Random = () => 0.5 };
            CancellationToken ct = TestContext.Current.CancellationToken;
            static Task Instant(TimeSpan wait, CancellationToken token) => Task.CompletedTask;

            gate.Failed(await gate.EnterAsync(Instant, ct), null);
            RetryGate.Pass probe = await gate.EnterAsync(Instant, ct);
            Assert.True(probe.IsProbe);
            Task<RetryGate.Pass> waiting = gate.EnterAsync(Instant, ct);
            await Task.Delay(50, ct);
            Assert.False(waiting.IsCompleted);

            gate.Abandoned(probe);

            Assert.True((await waiting.WaitAsync(TimeSpan.FromSeconds(5), ct)).IsProbe);
        }

        [Fact]
        public async Task Any_other_exception_drops_the_event_and_closes_the_gate()
        {
            ScriptedHandler plugin = new(Throws(new TransientHandlerException("down")), Throws(new FormatException("bad event")));
            (PluginFilterHandler handler, List<TimeSpan> waits) = Create(plugin);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(2, plugin.Calls);
            Assert.Single(waits);
            Assert.False(handler.Gate.IsOpen);
        }

        [Fact]
        public async Task A_handlers_own_cancellation_drops_the_event()
        {
            ScriptedHandler plugin = new(Throws(new TaskCanceledException("its own timeout")));
            (PluginFilterHandler handler, List<TimeSpan> waits) = Create(plugin);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(1, plugin.Calls);
            Assert.Empty(waits);
        }

        [Fact]
        public async Task Stopping_ends_the_wait_and_keeps_the_event()
        {
            using CancellationTokenSource stop = new();
            ScriptedHandler plugin = new(Throws(new TransientHandlerException("down")));
            (PluginFilterHandler handler, _) = Create(plugin);
            handler.Delay = async (wait, ct) =>
            {
                await stop.CancelAsync();
                await Task.Delay(wait, ct);
            };

            // The worker leaves the event in the pending-events store when the handler is cancelled.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.HandleAsync(Change, stop.Token));
            Assert.Equal(1, plugin.Calls);
        }

        [Fact]
        public async Task Stopping_during_the_call_keeps_the_event_and_hands_the_probe_over()
        {
            using CancellationTokenSource stop = new();
            ScriptedHandler plugin = new(async (_, ct) =>
            {
                await stop.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return null;
            });
            (PluginFilterHandler handler, _) = Create(plugin);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.HandleAsync(Change, stop.Token));
            Assert.False(handler.Gate.IsOpen);
        }

        [Fact]
        public async Task Calls_retries_drops_and_lag_are_measured()
        {
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            ScriptedHandler plugin = new(Throws(new TransientHandlerException("down")), Returns(), Throws(new InvalidOperationException("bug")));
            (PluginFilterHandler handler, _) = Create(plugin, metrics: metrics);

            await handler.HandleAsync(Change with { DetectedAt = DateTimeOffset.UtcNow.AddSeconds(-30) }, TestContext.Current.CancellationToken);
            await handler.HandleAsync(Change, TestContext.Current.CancellationToken); // fails for good

            List<(double Value, Dictionary<string, object?> Tags)> calls = capture.Recorded("beryllium.handler.duration");
            Assert.Equal(["retry", "success", "failed"], calls.Select(static c => c.Tags["outcome"]));
            Assert.All(calls, static c => Assert.Equal("users", c.Tags["filter"]));
            Assert.Equal(1, capture.Sum("beryllium.handler.retries", ("filter", "users")));
            Assert.Equal(1, capture.Sum("beryllium.handler.dropped", ("filter", "users")));
            Assert.InRange(Assert.Single(capture.Recorded("beryllium.delivery.lag")).Value, 30, 90);
        }

        [Fact]
        public async Task A_stop_during_the_wait_is_not_counted_as_a_retry()
        {
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            (PluginFilterHandler handler, _) = Create(new ScriptedHandler(Throws(new TransientHandlerException("down"))), metrics: metrics);
            handler.Delay = async (_, ct) =>
            {
                await stop.CancelAsync();
                ct.ThrowIfCancellationRequested();
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.HandleAsync(Change, stop.Token));

            Assert.Equal("retry", Assert.Single(capture.Recorded("beryllium.handler.duration")).Tags["outcome"]);
            Assert.Equal(0, capture.Sum("beryllium.handler.retries"));
        }

        [Fact]
        public async Task A_response_without_a_writer_account_is_refused()
        {
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            (PluginFilterHandler handler, _) = Create(new ScriptedHandler(Returns(new HandlerResponse(new DeleteEntry("cn=x,o=org")))), metrics: metrics);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Null(handler.WriteBack);
            Assert.Equal(1, capture.Sum("beryllium.writeback.refused", ("filter", "users"), ("reason", "no-password")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_handler_with_nothing_to_write_writes_nothing(bool none)
        {
            HandlerResponse? response = none ? HandlerResponse.None : null;
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            (PluginFilterHandler handler, _) = Create(new ScriptedHandler(Returns(response)), metrics: metrics);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(0, capture.Sum("beryllium.writeback.refused"));
        }

        [Fact]
        public async Task Disposing_disposes_the_filters_handler()
        {
            DisposablePlugin plugin = new();
            (PluginFilterHandler handler, _) = Create(plugin);

            await handler.DisposeAsync();

            Assert.True(plugin.Disposed);
        }

        [Fact]
        public async Task An_exception_after_the_cancellation_counts_as_interrupted()
        {
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using CancellationTokenSource stop = new();
            ScriptedHandler plugin = new(async (_, _) =>
            {
                await stop.CancelAsync();
                throw new InvalidOperationException("the connection was closed");
            });
            (PluginFilterHandler handler, _) = Create(plugin, metrics: metrics);

            OperationCanceledException ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.HandleAsync(Change, stop.Token));

            Assert.Null(ex.InnerException); // it would hold on to the handler's types
            Assert.Empty(capture.Recorded("beryllium.handler.dropped"));
        }

        [Fact]
        public async Task The_service_builds_the_handler_of_the_filters_assembly()
        {
            ServiceCollection services = new();
            services.AddLogging();
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Host"] = "xiam.local",
                ["Beryllium:Drivers:0:Name"] = "users",
                ["Beryllium:Drivers:0:Filter:BaseDn"] = "o=org",
                ["Beryllium:Drivers:0:HandlerAssembly"] = TestPlugin.Assembly,
                ["Beryllium:Drivers:0:HandlerClass"] = TestPlugin.Class,
                ["Beryllium:Drivers:0:Reply"] = "# for {dn}",
            }).Build();
            services.AddSingleton(configuration);
            new Startup(configuration, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment(), AppContext.BaseDirectory)
                .ConfigureBeryllium(services);
            using ServiceProvider provider = services.BuildServiceProvider();
            using MetricCapture capture = new(provider.GetRequiredService<BerylliumMetrics>());
            BerylliumOptions options = provider.GetRequiredService<BerylliumOptions>();

            IFilterHandler handler = provider.GetRequiredService<FilterHandlerFactory>().Create(options.Drivers[0], configuration);
            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            PluginFilterHandler plugin = Assert.IsType<PluginFilterHandler>(handler);
            Assert.Equal("Beryllium.Tests.Plugin.EchoHandler", plugin.Handler.GetType().FullName);
            HandlerResponse? response = await plugin.Handler.HandleAsync(Change, TestContext.Current.CancellationToken);
            ModifyEntry record = Assert.IsType<ModifyEntry>(Assert.Single(Assert.IsType<HandlerResponse>(response).Records));
            Assert.Equal("cn=jane,ou=users,o=org", record.Dn);
            AttributeModification modification = Assert.Single(record.Modifications);
            Assert.Equal(ModificationKind.Replace, modification.Kind);
            Assert.Equal("description", modification.Attribute);
            Assert.Equal("# for cn=jane,ou=users,o=org"u8.ToArray(), Assert.Single(modification.Values));
            Assert.Equal("success", Assert.Single(capture.Recorded("beryllium.handler.duration")).Tags["outcome"]);
        }
    }
}