using System.Net;
using System.Text.Json;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Http;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Beryllium.Tests;

public class RestHandlerTests
{
    private const string Url = "https://idm.example/beryllium/users";
    private const string Account = "cn=a1,ou=accounts,ou=administration,o=sys";

    private static readonly DirectoryChangeEvent Change = new(
        "users", DirectoryChangeType.Modify, "cn=jane,ou=users,o=org", null,
        new DateTimeOffset(2026, 12, 12, 8, 0, 1, TimeSpan.Zero),
        [new AttributeChange("mail", AttributeChangeKind.Added, ["jane@xiam.local"], [])])
    {
        EventType = "AddValue",
        EventId = "1765526400.1.3",
        DeliveryId = Guid.Parse("6f1c2b3a-4d5e-4f60-8a7b-9c0d1e2f3a4b"),
        EventTime = new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero),
        ChangeTime = new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero),
        Perpetrator = "cn=admin,ou=users,ou=administration,o=sys",
        ObjectClass = "inetOrgPerson",
        Syntax = "2.16.840.1.113719.1.1.5.1.3",
    };

    private static readonly FakeTimeProvider Clock = new(DateTimeOffset.FromUnixTimeSeconds(1111111109));

    private static RequestSigner Signer => new(Base32.Decode(RequestSignerTests.TestSeed), Clock);

    private static (RestHandler Handler, FakeHttp Http, List<TimeSpan> Waits) Create(
        string? account = Account, int maxRetryDelaySeconds = 300, params Func<HttpRequestMessage, HttpResponseMessage>[] answers)
    {
        var http = new FakeHttp(answers);
        var options = new BerylliumOptions { Rest = { MaxRetryDelaySeconds = maxRetryDelaySeconds } };
        var filter = new MonitoredSearch { Name = "users", BaseDn = "ou=users,o=org", Account = account is null ? null : new Credentials { User = account }, Url = Url };
        var waits = new List<TimeSpan>();
        var handler = new RestHandler(filter, http, Signer, options, NullLogger<RestHandler>.Instance)
        {
            Delay = (wait, ct) => { waits.Add(wait); return Task.CompletedTask; },
        };
        handler.Gate.Time = new FakeTimeProvider(); // waits are exact: no time passes between opening and waiting
        handler.Gate.Random = () => 0.5; // no jitter (the factor is 1)
        return (handler, http, waits);
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Answer(HttpStatusCode status, string body = "") =>
        _ => new HttpResponseMessage(status) { Content = new StringContent(body) };

    [Fact]
    public async Task Posts_the_change_as_json_with_the_filter_and_its_account()
    {
        var (handler, http, _) = Create(answers: Answer(HttpStatusCode.OK));

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(Url, request.Uri);
        Assert.Equal("application/json", request.ContentType);
        Assert.Equal("6f1c2b3a-4d5e-4f60-8a7b-9c0d1e2f3a4b", request.DeliveryId);
        Assert.Equal("utf-8", request.CharSet);
        Assert.Null(request.Authorization);
        Assert.Equal("1111111109", request.Timestamp);
        Assert.Equal(BerylliumSignature.Compute(Base32.Decode(RequestSignerTests.TestSeed), 1111111109, Change.DeliveryId,
            System.Text.Encoding.UTF8.GetBytes(request.Body)), request.Signature);

        var json = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal("users", json.GetProperty("filter").GetString());
        Assert.Equal(Account, json.GetProperty("account").GetString());
        Assert.Equal("Modify", json.GetProperty("changeType").GetString());
        Assert.Equal("AddValue", json.GetProperty("eventType").GetString());
        Assert.Equal("cn=jane,ou=users,o=org", json.GetProperty("dn").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("previousDn").ValueKind);
        var attribute = Assert.Single(json.GetProperty("attributeChanges").EnumerateArray());
        Assert.Equal("mail", attribute.GetProperty("attribute").GetString());
        Assert.Equal("Added", attribute.GetProperty("kind").GetString());
        Assert.Equal("jane@xiam.local", Assert.Single(attribute.GetProperty("addedValues").EnumerateArray()).GetString());
        Assert.Empty(attribute.GetProperty("removedValues").EnumerateArray());
        Assert.Equal("cn=admin,ou=users,ou=administration,o=sys", json.GetProperty("perpetrator").GetString());
        Assert.Equal("inetOrgPerson", json.GetProperty("objectClass").GetString());
        Assert.Equal("6f1c2b3a-4d5e-4f60-8a7b-9c0d1e2f3a4b", json.GetProperty("deliveryId").GetString());
        Assert.Equal(Change.ChangeTime, json.GetProperty("changeTime").GetDateTimeOffset());
        Assert.False(json.GetProperty("replayed").GetBoolean());
        foreach (string left in new[] { "eventId", "eventTime", "syntax", "detectedAt" })
        {
            Assert.False(json.TryGetProperty(left, out _), $"{left} is not sent");
        }

        Assert.Equal(
            ["filter", "account", "deliveryId", "changeType", "eventType", "dn", "previousDn", "attributeChanges",
             "perpetrator", "objectClass", "changeTime", "replayed"],
            json.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Without_an_account_the_account_is_null()
    {
        var (handler, http, _) = Create(account: null, answers: Answer(HttpStatusCode.NoContent));

        await handler.HandleAsync(Change with { EventId = null }, TestContext.Current.CancellationToken);

        var request = Assert.Single(http.Requests);
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(request.Body).RootElement.GetProperty("account").ValueKind);
        Assert.Equal("6f1c2b3a-4d5e-4f60-8a7b-9c0d1e2f3a4b", request.DeliveryId); // sent even without an eDirectory timestamp
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task A_busy_or_failing_receiver_gets_the_event_again(HttpStatusCode status)
    {
        var (handler, http, waits) = Create(answers: [Answer(status), Answer(HttpStatusCode.OK)]);

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(http.Requests[0].Body, http.Requests[1].Body);
        Assert.Equal(http.Requests[0].DeliveryId, http.Requests[1].DeliveryId);
        Assert.Equal([TimeSpan.FromSeconds(1)], waits);
    }

    [Fact]
    public async Task Every_attempt_is_signed_with_a_fresh_timestamp()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1111111109));
        var http = new FakeHttp([Answer(HttpStatusCode.ServiceUnavailable), Answer(HttpStatusCode.OK)]);
        var filter = new MonitoredSearch { Name = "users", BaseDn = "o=org", Url = Url };
        var handler = new RestHandler(filter, http, new RequestSigner(Base32.Decode(RequestSignerTests.TestSeed), clock), new BerylliumOptions(),
            NullLogger<RestHandler>.Instance)
        { Delay = (wait, _) => { clock.Advance(wait); return Task.CompletedTask; } };
        handler.Gate.Time = clock;
        handler.Gate.Random = () => 0.5;

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(["1111111109", "1111111110"], http.Requests.Select(r => r.Timestamp));
        Assert.NotEqual(http.Requests[0].Signature, http.Requests[1].Signature);
        Assert.All(http.Requests, r => Assert.Matches("^sha256=[0-9a-f]{64}$", r.Signature!));
    }

    [Fact]
    public async Task No_connection_is_tried_again()
    {
        var (handler, http, waits) = Create(answers: [_ => throw new HttpRequestException("No such host is known."), Answer(HttpStatusCode.OK)]);

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        Assert.Equal(2, http.Requests.Count);
        Assert.Single(waits);
    }

    [Fact]
    public async Task The_wait_doubles_up_to_the_maximum()
    {
        var fail = Answer(HttpStatusCode.BadGateway);
        var (handler, http, waits) = Create(maxRetryDelaySeconds: 3, answers: [fail, fail, fail, fail, Answer(HttpStatusCode.OK)]);

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        Assert.Equal(5, http.Requests.Count);
        Assert.Equal([1, 2, 3, 3], waits.Select(w => w.TotalSeconds));
    }

    [Fact]
    public async Task Retry_after_is_followed()
    {
        var (handler, _, waits) = Create(answers:
        [
            _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(7)) } },
            Answer(HttpStatusCode.OK),
        ]);

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        Assert.Equal([TimeSpan.FromSeconds(7 * 1.125)], waits); // never earlier than asked: jitter only adds (here 12.5 %)
    }

    [Theory]
    [InlineData(0.0, 0.75)]
    [InlineData(0.5, 1.0)]
    [InlineData(0.999, 1.2495)]
    public void Backoff_waits_are_randomized_by_a_quarter(double random, double factor)
    {
        var gate = new ReceiverGate(TimeSpan.FromSeconds(300)) { Random = () => random };

        Assert.Equal(TimeSpan.FromSeconds(8 * factor), gate.Jittered(TimeSpan.FromSeconds(8), null));
        Assert.Equal(TimeSpan.FromSeconds(300), new ReceiverGate(TimeSpan.FromSeconds(300)) { Random = () => 0.999 }
            .Jittered(TimeSpan.FromSeconds(300), null)); // never above the maximum
    }

    [Theory]
    [InlineData(0.0, 20)]
    [InlineData(0.5, 22.5)]
    public void Retry_after_waits_are_never_earlier_than_asked(double random, double seconds)
    {
        var gate = new ReceiverGate(TimeSpan.FromSeconds(300)) { Random = () => random };

        Assert.Equal(TimeSpan.FromSeconds(seconds), gate.Jittered(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20)));
        // 290 plus jitter would pass the maximum: the wait is what was asked.
        Assert.Equal(TimeSpan.FromSeconds(290), gate.Jittered(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(290)));
        Assert.Equal(TimeSpan.FromSeconds(300), gate.Jittered(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1))); // capped
    }

    [Fact]
    public async Task Workers_of_a_filter_wait_together_while_one_probes_the_receiver()
    {
        const int workers = 4;
        var firstWave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var http = new FakeHttp([Answer(HttpStatusCode.OK)])
        {
            Respond = async (request, ct) =>
            {
                int call = Interlocked.Increment(ref calls);
                if (call <= workers)
                {
                    if (call == workers)
                    {
                        firstWave.TrySetResult();
                    }

                    await firstWave.Task.WaitAsync(ct); // all four are under way before any answer
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
                await Task.Yield();
                return new HttpResponseMessage(call == workers + 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
            },
        };
        var waits = new System.Collections.Concurrent.ConcurrentQueue<TimeSpan>();
        var filter = new MonitoredSearch { Name = "users", BaseDn = "o=org", Url = Url, Workers = workers };
        var handler = new RestHandler(filter, http, Signer, new BerylliumOptions(), NullLogger<RestHandler>.Instance)
        {
            Delay = async (wait, ct) => { waits.Enqueue(wait); await Task.Yield(); },
        };
        var clock = new FakeTimeProvider();
        handler.Gate.Time = clock;
        handler.Gate.Random = () => 0.5;

        await Task.WhenAll(Enumerable.Range(0, workers).Select(i => Task.Run(() =>
            handler.HandleAsync(Change with { Dn = $"cn=u{i},o=org" }, TestContext.Current.CancellationToken))));

        // 4 in the first wave, one failed probe, one probe that gets through, then the other 3.
        Assert.Equal(workers + 2 + (workers - 1), calls);
        Assert.False(handler.Gate.IsOpen);
        // The wave opened the gate once (1 s), not four times; the failed probe doubled it (2 s).
        Assert.Equal([1.0, 2.0], waits.Select(w => w.TotalSeconds).Distinct().Order());
    }

    [Fact]
    public async Task While_the_gate_is_open_no_worker_sends_until_the_probe_gets_through()
    {
        var clock = new FakeTimeProvider();
        var gate = new ReceiverGate(TimeSpan.FromSeconds(300)) { Time = clock, Random = () => 0.5 };
        var ct = TestContext.Current.CancellationToken;
        Func<TimeSpan, CancellationToken, Task> realDelay = (wait, token) => Task.Delay(wait, clock, token);

        var first = await gate.EnterAsync(realDelay, ct);
        Assert.Equal(TimeSpan.FromSeconds(1), gate.Failed(first, null));
        Assert.Equal(TimeSpan.FromSeconds(1), gate.Failed(first, null)); // a second report of the same wave does not double it

        var a = gate.EnterAsync(realDelay, ct);
        var b = gate.EnterAsync(realDelay, ct);
        await Task.Delay(50, ct);
        Assert.False(a.IsCompleted || b.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1));
        var probe = await Task.WhenAny(a, b).Unwrap();
        Assert.True(probe.IsProbe);
        var other = a.IsCompleted && (await a).IsProbe ? b : a;
        await Task.Delay(50, ct);
        Assert.False(other.IsCompleted); // waits for the probe's answer

        Assert.True(gate.Succeeded());
        Assert.False((await other.WaitAsync(TimeSpan.FromSeconds(5), ct)).IsProbe);
    }

    [Fact]
    public async Task A_probe_that_is_stopped_hands_over_to_another_worker()
    {
        var gate = new ReceiverGate(TimeSpan.FromSeconds(300)) { Time = new FakeTimeProvider(), Random = () => 0.5 };
        var ct = TestContext.Current.CancellationToken;
        Func<TimeSpan, CancellationToken, Task> instant = (_, _) => Task.CompletedTask;

        gate.Failed(await gate.EnterAsync(instant, ct), null);
        var probe = await gate.EnterAsync(instant, ct);
        Assert.True(probe.IsProbe);
        var waiting = gate.EnterAsync(instant, ct);
        await Task.Delay(50, ct);
        Assert.False(waiting.IsCompleted);

        gate.Abandoned(probe);

        Assert.True((await waiting.WaitAsync(TimeSpan.FromSeconds(5), ct)).IsProbe);
    }

    [Fact]
    public async Task A_refusal_also_shows_the_receiver_is_back()
    {
        var (handler, http, waits) = Create(answers: [Answer(HttpStatusCode.ServiceUnavailable), Answer(HttpStatusCode.BadRequest)]);

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        Assert.Equal(2, http.Requests.Count);
        Assert.False(handler.Gate.IsOpen);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    public async Task An_event_the_receiver_refuses_is_dropped(HttpStatusCode status)
    {
        var (handler, http, waits) = Create(answers: Answer(status, "bad event"));

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        Assert.Single(http.Requests);
        Assert.Empty(waits);
    }

    [Fact]
    public async Task Stopping_ends_the_wait_and_keeps_the_event()
    {
        using var stop = new CancellationTokenSource();
        var (handler, http, _) = Create(answers: Answer(HttpStatusCode.ServiceUnavailable));
        handler.Delay = async (wait, ct) =>
        {
            await stop.CancelAsync();
            await Task.Delay(wait, ct);
        };

        // The worker leaves the event in the pending-events folder when the handler is cancelled.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.HandleAsync(Change, stop.Token));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_slow_receiver_counts_as_failed_and_is_tried_again()
    {
        var http = new FakeHttp([]);
        int calls = 0;
        http.Respond = async (request, ct) =>
        {
            if (++calls == 1)
            {
                await Task.Delay(Timeout.Infinite, ct); // never answers; the handler's timeout cancels it
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        var options = new BerylliumOptions { Rest = { TimeoutSeconds = 1 } };
        var filter = new MonitoredSearch { Name = "users", BaseDn = "o=org", Url = Url };
        var handler = new RestHandler(filter, http, Signer, options, NullLogger<RestHandler>.Instance) { Delay = (_, _) => Task.CompletedTask };

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Attempts_retries_drops_and_lag_are_measured()
    {
        using var metrics = new BerylliumMetrics();
        using var capture = new MetricCapture(metrics);
        var http = new FakeHttp([Answer(HttpStatusCode.ServiceUnavailable), Answer(HttpStatusCode.OK), Answer(HttpStatusCode.BadRequest)]);
        var filter = new MonitoredSearch { Name = "users", BaseDn = "o=org", Url = Url };
        var handler = new RestHandler(filter, http, Signer, new BerylliumOptions(), NullLogger<RestHandler>.Instance, metrics)
        {
            Delay = (_, _) => Task.CompletedTask,
        };

        await handler.HandleAsync(Change with { DetectedAt = DateTimeOffset.UtcNow.AddSeconds(-30) }, TestContext.Current.CancellationToken);
        await handler.HandleAsync(Change, TestContext.Current.CancellationToken); // refused with 400

        var attempts = capture.Recorded("beryllium.rest.request.duration");
        Assert.Equal(["retry", "success", "refused"], attempts.Select(a => a.Tags["outcome"]));
        Assert.Equal([503, 200, 400], attempts.Select(a => a.Tags["http.response.status_code"]));
        Assert.All(attempts, a => Assert.Equal("users", a.Tags["filter"]));
        Assert.Equal(1, capture.Sum("beryllium.rest.retries", ("filter", "users")));
        Assert.Equal(1, capture.Sum("beryllium.rest.dropped", ("filter", "users"), ("http.response.status_code", 400)));
        var lag = Assert.Single(capture.Recorded("beryllium.delivery.lag"));
        Assert.InRange(lag.Value, 30, 90);
    }

    [Fact]
    public async Task A_timeout_or_unreachable_receiver_is_measured_without_a_status()
    {
        using var metrics = new BerylliumMetrics();
        using var capture = new MetricCapture(metrics);
        int calls = 0;
        var http = new FakeHttp([Answer(HttpStatusCode.OK)])
        {
            Respond = async (request, ct) =>
            {
                if (++calls == 1)
                {
                    throw new HttpRequestException("connection refused");
                }

                if (calls == 2)
                {
                    await Task.Delay(Timeout.Infinite, ct); // ends when the 1-second attempt timeout cancels it
                }

                return new HttpResponseMessage(HttpStatusCode.OK);
            },
        };
        var filter = new MonitoredSearch { Name = "users", BaseDn = "o=org", Url = Url };
        var handler = new RestHandler(filter, http, Signer, new BerylliumOptions { Rest = { TimeoutSeconds = 1 } },
            NullLogger<RestHandler>.Instance, metrics)
        { Delay = (_, _) => Task.CompletedTask };

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        var attempts = capture.Recorded("beryllium.rest.request.duration");
        Assert.Equal(["error", "timeout", "success"], attempts.Select(a => a.Tags["outcome"]));
        Assert.False(attempts[0].Tags.ContainsKey("http.response.status_code"));
        Assert.False(attempts[1].Tags.ContainsKey("http.response.status_code"));
        Assert.Equal(2, capture.Sum("beryllium.rest.retries"));
    }

    [Fact]
    public async Task A_stop_during_the_wait_is_not_counted_as_a_retry()
    {
        using var metrics = new BerylliumMetrics();
        using var capture = new MetricCapture(metrics);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var http = new FakeHttp([Answer(HttpStatusCode.ServiceUnavailable)]);
        var filter = new MonitoredSearch { Name = "users", BaseDn = "o=org", Url = Url };
        var handler = new RestHandler(filter, http, Signer, new BerylliumOptions(), NullLogger<RestHandler>.Instance, metrics)
        {
            Delay = async (_, ct) =>
            {
                await stop.CancelAsync();
                ct.ThrowIfCancellationRequested();
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.HandleAsync(Change, stop.Token));

        Assert.Equal("retry", Assert.Single(capture.Recorded("beryllium.rest.request.duration")).Tags["outcome"]);
        Assert.Equal(0, capture.Sum("beryllium.rest.retries"));
    }

    [Fact]
    public async Task Reading_the_error_body_is_not_part_of_the_measured_duration()
    {
        using var metrics = new BerylliumMetrics();
        using var capture = new MetricCapture(metrics);
        var http = new FakeHttp([_ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new SlowContent(TimeSpan.FromSeconds(1)) }]);
        var filter = new MonitoredSearch { Name = "users", BaseDn = "o=org", Url = Url };
        var handler = new RestHandler(filter, http, Signer, new BerylliumOptions(), NullLogger<RestHandler>.Instance, metrics);

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        var attempt = Assert.Single(capture.Recorded("beryllium.rest.request.duration"));
        Assert.Equal("refused", attempt.Tags["outcome"]);
        Assert.InRange(attempt.Value, 0, 0.5);
    }

    /// <summary>An answer body that takes a while to arrive.</summary>
    private sealed class SlowContent(TimeSpan delay) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            await Task.Delay(delay);
            await stream.WriteAsync("too slow"u8.ToArray());
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task The_rest_handler_the_service_builds_records_metrics()
    {
        var services = new ServiceCollection().AddLogging();
        new Startup(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Beryllium:Host"] = "xiam.local",
            ["Beryllium:Rest:Seed"] = RequestSignerTests.TestSeed,
            ["Beryllium:Filters:0:Name"] = "users",
            ["Beryllium:Filters:0:BaseDn"] = "o=org",
            ["Beryllium:Filters:0:Url"] = Url,
        }).Build(), new Microsoft.Extensions.Hosting.Internal.HostingEnvironment(), AppContext.BaseDirectory)
            .ConfigureBeryllium(services);
        var http = new FakeHttp([Answer(HttpStatusCode.OK)]);
        services.AddSingleton<IHttpClientFactory>(http); // replaces the real one: the last registration wins
        using var provider = services.BuildServiceProvider();
        using var capture = new MetricCapture(provider.GetRequiredService<BerylliumMetrics>());
        var filter = new MonitoredSearch { Name = "users", BaseDn = "o=org", Url = Url };

        var handler = provider.GetRequiredService<IFilterHandlerFactory>().Create(filter);
        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        Assert.Equal("success", Assert.Single(capture.Recorded("beryllium.rest.request.duration")).Tags["outcome"]);
    }

    [Fact]
    public void Every_filter_gets_the_rest_handler()
    {
        var filter = new MonitoredSearch { Name = "1st-floor", BaseDn = "o=org", Account = new Credentials { User = Account }, Url = Url };
        var services = new ServiceCollection().AddLogging().AddSingleton(new BerylliumOptions()).AddSingleton(Signer);
        services.AddHttpClient(RestHandler.HttpClientName);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<RestHandler>(new FilterHandlerFactory(provider).Create(filter));

        filter.Url = null;
        var ex = Assert.Throws<InvalidOperationException>(() => new FilterHandlerFactory(provider).Create(filter));
        Assert.Contains("no Url is set", ex.Message);
    }

    [Fact]
    public async Task An_unknown_charset_or_oversized_error_body_does_not_abort_retries()
    {
        var badCharset503 = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new ByteArrayContent("temporary upstream error"u8.ToArray()),
        };
        badCharset503.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain")
        {
            CharSet = "not-a-real-charset",
        };
        var huge502 = new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            // Multi-byte UTF-8 ('€' = 3 bytes) across the 2001-byte read cap, plus thousands of trailing bytes.
            Content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(new string('€', 3000))),
        };

        var (handler, http, waits) = Create(answers: [_ => badCharset503, _ => huge502, Answer(HttpStatusCode.OK)]);

        await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

        Assert.Equal(3, http.Requests.Count);
        Assert.Equal(2, waits.Count);
    }

    [Fact]
    public void The_service_registers_the_rest_client()
    {
        var services = new ServiceCollection();
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Beryllium:Host"] = "xiam.local",
            ["Beryllium:Rest:Seed"] = RequestSignerTests.TestSeed,
            ["Beryllium:Filters:0:Name"] = "users",
            ["Beryllium:Filters:0:BaseDn"] = "o=org",
            ["Beryllium:Filters:0:Url"] = Url,
        }).Build();
        new Startup(configuration, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment(), AppContext.BaseDirectory)
            .ConfigureBeryllium(services);
        services.AddLogging();
        using var provider = services.BuildServiceProvider();

        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(RestHandler.HttpClientName);
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
        Assert.Matches("^sha256=[0-9a-f]{64}$", provider.GetRequiredService<RequestSigner>().Sign(Guid.NewGuid(), "{}"u8).Signature);

        var factoryOptions = provider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.Extensions.Http.HttpClientFactoryOptions>>()
            .Get(RestHandler.HttpClientName);
        var builder = provider.GetRequiredService<Microsoft.Extensions.Http.HttpMessageHandlerBuilder>();
        builder.Name = RestHandler.HttpClientName;
        foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        Assert.False(Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler).AllowAutoRedirect);

        var hostOptions = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.Extensions.Hosting.HostOptions>>().Value;
        Assert.Equal(TimeSpan.FromSeconds(25), hostOptions.ShutdownTimeout);
    }

    private sealed record Sent(HttpMethod Method, string Uri, string? ContentType, string? CharSet, string? DeliveryId,
        string? Authorization, string? Timestamp, string? Signature, string Body);

    /// <summary>An IHttpClientFactory whose clients answer from a list instead of the network, and record what was sent.</summary>
    private sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage>[] answers) : HttpMessageHandler, IHttpClientFactory
    {
        public List<Sent> Requests { get; } = [];

        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Respond { get; set; }

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(RestHandler.HttpClientName, name);
            return new HttpClient(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add(new Sent(request.Method, request.RequestUri!.ToString(), request.Content?.Headers.ContentType?.MediaType,
                request.Content?.Headers.ContentType?.CharSet, Header(request, RestHandler.DeliveryIdHeader),
                request.Headers.Authorization?.ToString(), Header(request, RequestSigner.TimestampHeader),
                Header(request, RequestSigner.SignatureHeader), body));
            if (Respond is not null)
            {
                return await Respond(request, ct);
            }

            return answers[Math.Min(Requests.Count, answers.Length) - 1](request);
        }

        private static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? values.Single() : null;
    }
}