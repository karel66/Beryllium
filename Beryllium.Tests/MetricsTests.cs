using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Beryllium.Tests;

public sealed class MetricsTests : IDisposable
{
    private static readonly MonitoredSearch Users = new() { Name = "users", BaseDn = "ou=users,o=x" };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-metrics-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly BerylliumMetrics _metrics;

    /// <summary>Reports pending.db in <paramref name="directory"/>, read as the service reads it.</summary>
    private void TrackSpool(string directory, string[] filters) =>
        _metrics.TrackSpool(() => SpoolStore.CountsOf(directory, BerylliumMetrics.SpoolBusyTimeout), filters);
    private readonly MetricCapture _capture;

    public MetricsTests()
    {
        _metrics = new BerylliumMetrics(_time);
        _capture = new MetricCapture(_metrics);
    }

    public void Dispose()
    {
        _capture.Dispose();
        _metrics.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static PendingEvent Mail(string dn, string value) => PendingEvent.From(
        new EdirEvent((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Entry: dn, Attribute: "mail",
            Value: System.Text.Encoding.UTF8.GetBytes(value)),
        new ClassifiedEvent(DirectoryChangeType.Modify, dn, null, new AttributeChange("mail", AttributeChangeKind.Added, [value], [])),
        DateTimeOffset.UtcNow);

    [Fact]
    public void Spool_counts_are_reported_per_filter_including_empty_ones()
    {
        using (var store = new SpoolStore(_dir, NullLogger.Instance))
        {
            var users = store.For("users");
            users.Add(Mail("cn=a,ou=users,o=x", "1"));
            users.Add(Mail("cn=b,ou=users,o=x", "2"));
            users.Poison(users.Add(Mail("cn=c,ou=users,o=x", "3")), "test");
            store.For("old").Add(Mail("cn=d,ou=users,o=x", "4"));
            store.Flush();

            TrackSpool(_dir, ["users", "groups"]);

            Assert.Equal(2, _capture.Value("beryllium.spool.pending", "filter", "users"));
            Assert.Equal(0, _capture.Value("beryllium.spool.pending", "filter", "groups"));
            Assert.Equal(1, _capture.Value("beryllium.spool.pending", "filter", "old")); // no longer configured, still reported
            Assert.Equal(1, _capture.Value("beryllium.spool.poison", "filter", "users"));
            Assert.Equal(0, _capture.Value("beryllium.spool.poison", "filter", "groups"));
        }

        _metrics.UntrackSpool();
        Assert.Empty(_capture.Observe("beryllium.spool.pending"));
    }

    [Fact]
    public void Spool_counts_are_read_again_only_after_the_cache_time()
    {
        using var store = new SpoolStore(_dir, NullLogger.Instance);
        var users = store.For("users");
        users.Add(Mail("cn=a,ou=users,o=x", "1"));
        TrackSpool(_dir, ["users"]);
        Assert.Equal(1, _capture.Value("beryllium.spool.pending", "filter", "users"));

        users.Add(Mail("cn=b,ou=users,o=x", "2"));

        _time.Advance(BerylliumMetrics.SpoolCacheTime - TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, _capture.Value("beryllium.spool.pending", "filter", "users")); // within the cache time
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, _capture.Value("beryllium.spool.pending", "filter", "users"));
    }

    [Fact]
    public void An_unreadable_spool_reports_nothing_and_is_not_read_again_within_the_cache_time()
    {
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, SpoolStore.DatabaseName);
        File.WriteAllText(path, "this is not a SQLite database, just text long enough to have a header of 100 bytes and more........");
        TrackSpool(_dir, ["users"]);

        Assert.Empty(_capture.Observe("beryllium.spool.pending"));
        Assert.Empty(_capture.Observe("beryllium.spool.poison"));

        File.Delete(path);
        using (var store = new SpoolStore(_dir, NullLogger.Instance))
        {
            store.For("users").Add(Mail("cn=a,ou=users,o=x", "1"));
        }

        Assert.Empty(_capture.Observe("beryllium.spool.pending")); // the failure is cached too
        _time.Advance(BerylliumMetrics.SpoolCacheTime);
        Assert.Equal(1, _capture.Value("beryllium.spool.pending", "filter", "users"));
    }

    [Fact]
    public void Without_a_database_the_spool_counts_are_zero()
    {
        TrackSpool(_dir, ["users"]);

        Assert.Equal(0, _capture.Value("beryllium.spool.pending", "filter", "users"));
    }

    [Fact]
    public void Queue_depths_and_stream_state_follow_the_session()
    {
        using var session = new CancellationTokenSource();
        var handler = new NoHandler();
        using var worker = new FilterWorker(Users, handler, NullLogger.Instance, session);
        var group = new FilterGroup(Users, [worker], spool: null);
        using var checker = new FilterChecker(null, null, NullLogger.Instance, session);
        var checks = new CheckStage([checker]);
        // Nothing is started, so everything posted stays queued.
        checks.Post(group, Mail("cn=a,ou=users,o=x", "1"));
        checks.Post(group, Mail("cn=b,ou=users,o=x", "2"));
        group.Deliver(Mail("cn=c,ou=users,o=x", "3"));

        Assert.Equal(0, _capture.Value("beryllium.stream.connected"));
        Assert.Null(_capture.Value("beryllium.stream.idle"));
        Assert.Empty(_capture.Observe("beryllium.check.queue.depth"));

        _metrics.SessionStarted([checker], [group]);
        _metrics.EventRead();
        _metrics.EventRead();

        Assert.Equal(1, _capture.Value("beryllium.stream.connected"));
        Assert.InRange(_capture.Value("beryllium.stream.idle")!.Value, 0, 60);
        Assert.Equal(2, _capture.Value("beryllium.check.queue.depth", "checker", "#1"));
        Assert.Equal(1, _capture.Value("beryllium.delivery.queue.depth", "filter", "users"));
        Assert.Equal(2, _capture.Sum("beryllium.stream.events"));
        Assert.Equal(1, _capture.Sum("beryllium.stream.sessions"));

        _metrics.StreamClosed(); // draining: queues still reported
        Assert.Equal(0, _capture.Value("beryllium.stream.connected"));
        Assert.Null(_capture.Value("beryllium.stream.idle"));
        Assert.Equal(1, _capture.Value("beryllium.delivery.queue.depth", "filter", "users"));

        checker.Dispose(); // a disposed checker is skipped, not an error
        Assert.Empty(_capture.Observe("beryllium.check.queue.depth"));

        _metrics.SessionEnded();
        Assert.Empty(_capture.Observe("beryllium.delivery.queue.depth"));
        _metrics.SessionFailed();
        Assert.Equal(1, _capture.Sum("beryllium.stream.failures"));
    }

    private static Startup StartupWith(Dictionary<string, string?> settings) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Beryllium:Host"] = "xiam.local",
            ["Beryllium:Rest:Seed"] = RequestSignerTests.TestSeed,
            ["Beryllium:Filters:0:Name"] = "users",
            ["Beryllium:Filters:0:BaseDn"] = "o=org",
            ["Beryllium:Filters:0:Url"] = "https://idm.example/users",
        }.Concat(settings).ToDictionary()).Build(),
        new Microsoft.Extensions.Hosting.Internal.HostingEnvironment(), AppContext.BaseDirectory);

    [Fact]
    public void The_meter_is_always_registered_and_otlp_export_only_with_an_endpoint()
    {
        var services = new ServiceCollection().AddLogging();
        StartupWith([]).ConfigureBeryllium(services);
        using (var provider = services.BuildServiceProvider())
        {
            Assert.Equal(BerylliumMetrics.MeterName, provider.GetRequiredService<BerylliumMetrics>().Meter.Name);
            Assert.Null(provider.GetService<OpenTelemetry.Metrics.MeterProvider>());
        }

        services = new ServiceCollection().AddLogging();
        StartupWith(new() { ["Beryllium:Metrics:OtlpEndpoint"] = "http://127.0.0.1:4317" }).ConfigureBeryllium(services);
        using (var provider = services.BuildServiceProvider())
        {
            Assert.NotNull(provider.GetService<OpenTelemetry.Metrics.MeterProvider>());
        }
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://collector:4317")]
    [InlineData("collector:4317")]
    public void A_bad_otlp_endpoint_fails_the_settings_check(string endpoint)
    {
        var options = new BerylliumOptions
        {
            Filters = [new MonitoredSearch { Name = "users", BaseDn = "o=org", Url = "https://idm.example/users" }],
            Rest = { Seed = RequestSignerTests.TestSeed },
            Metrics = { OtlpEndpoint = endpoint },
        };

        var failure = Assert.Single(new SettingsValidator().Validate(null, options).Failures!);
        Assert.StartsWith("Beryllium:Metrics: OtlpEndpoint must be", failure);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(MetricsOptions.MaxExportIntervalSeconds + 1)]
    [InlineData(3_000_000)] // * 1000 would overflow an int
    public void An_export_interval_out_of_range_fails_the_settings_check(int seconds)
    {
        var metrics = new MetricsOptions { OtlpEndpoint = "http://collector:4318", ExportIntervalSeconds = seconds };
        Assert.Contains("ExportIntervalSeconds must be between 1 and 86400", metrics.Problem());
        Assert.Null(new MetricsOptions().Problem());
        Assert.Null(new MetricsOptions { OtlpEndpoint = "http://c:4317", ExportIntervalSeconds = MetricsOptions.MaxExportIntervalSeconds }.Problem());
    }

    [Theory]
    [InlineData("Grpc", null)]
    [InlineData("grpc", null)]
    [InlineData(" HttpProtobuf ", null)]
    [InlineData("httpprotobuf", null)]
    [InlineData("http", "OtlpProtocol must be Grpc or HttpProtobuf")]
    [InlineData("", "OtlpProtocol must be Grpc or HttpProtobuf")]
    public void The_protocol_is_checked_as_text(string protocol, string? problem)
    {
        var metrics = new MetricsOptions { OtlpEndpoint = "http://collector:4317", OtlpProtocol = protocol };
        if (problem is null)
        {
            Assert.Null(metrics.Problem());
        }
        else
        {
            Assert.StartsWith(problem, metrics.Problem());
        }
    }

    [Fact]
    public void An_unknown_protocol_is_reported_with_the_other_settings_problems_instead_of_failing_the_binding()
    {
        var services = new ServiceCollection().AddLogging();
        StartupWith(new()
        {
            ["Beryllium:Metrics:OtlpEndpoint"] = "http://127.0.0.1:4317",
            ["Beryllium:Metrics:OtlpProtocol"] = "grpc-web",
        }).ConfigureBeryllium(services); // does not throw
        using var provider = services.BuildServiceProvider();

        Assert.Null(provider.GetService<OpenTelemetry.Metrics.MeterProvider>());
        var ex = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<BerylliumOptions>>().Value);
        Assert.Contains(ex.Failures, f => f.StartsWith("Beryllium:Metrics: OtlpProtocol must be Grpc or HttpProtobuf", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("http://collector:4318", "HttpProtobuf", "http://collector:4318/v1/metrics")]
    [InlineData("http://collector:4318/", "HttpProtobuf", "http://collector:4318/v1/metrics")]
    [InlineData("https://otel.example/custom/metrics", "HttpProtobuf", "https://otel.example/custom/metrics")]
    [InlineData("http://collector:4317", "Grpc", "http://collector:4317/")]
    public void An_http_endpoint_without_a_path_gets_the_metrics_path(string endpoint, string protocol, string expected)
    {
        var metrics = new MetricsOptions { OtlpEndpoint = endpoint, OtlpProtocol = protocol };
        Assert.Equal(new Uri(expected), metrics.EffectiveEndpoint());
    }

    private sealed class NoHandler : IDirectoryChangeHandler
    {
        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => Task.CompletedTask;
    }
}