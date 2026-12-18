using System.Net;
using System.Net.Http.Headers;
using System.Text;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Http;
using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Novell.Directory.Ldap;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Beryllium.Tests.Integration
{
    /// <summary>
    /// Write-back against a live eDirectory: a receiver (faked in-process) answers three events with signed LDIF scripts,
    /// and Beryllium applies them through the real connection pool. It CREATES objects, only inside a temporary container
    /// ou=beryllium-test-&lt;id&gt; under IntegrationTest:TempParentDn (default o=org), which it removes again.
    /// The account written as is IntegrationTest:WriteBackAccount (User, Password) when set, otherwise the monitor's
    /// Beryllium:Credentials. Runs only when IntegrationTest:Enabled and IntegrationTest:CreateObjects are true.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class WriteBackIntegrationTests
    {
        [Fact]
        public async Task Signed_LDIF_answers_are_applied_over_one_pooled_connection()
        {
            IConfiguration config = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile("appsettings.Development.json", optional: true)
                .AddUserSecrets<WriteBackIntegrationTests>(optional: true)
                .AddEnvironmentVariables()
                .Build();
            IConfigurationSection test = config.GetSection("IntegrationTest");
            Assert.SkipUnless(test.GetValue<bool>("Enabled") && test.GetValue<bool>("CreateObjects"),
                "Creates and deletes objects in a live eDirectory. Set IntegrationTest__Enabled=true and IntegrationTest__CreateObjects=true to run it.");

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;
            string id = Guid.NewGuid().ToString("N")[..8];
            string root = $"ou=beryllium-test-{id},{test["TempParentDn"] ?? "o=org"}";
            string people = $"ou=people,{root}";
            string item = $"cn=item,{people}", renamed = $"cn=item-renamed,{people}";
            string marker = $"wb-value-{id}"; // must never reach the log

            BerylliumOptions options = new();
            config.GetSection(BerylliumOptions.SectionName).Bind(options);
            Credentials account = test.GetSection("WriteBackAccount").Get<Credentials>() is { Dn: not null } configured
                ? configured
                : options.Credentials ?? throw new InvalidOperationException("Needs Beryllium:Credentials or IntegrationTest:WriteBackAccount.");
            output?.WriteLine($"Writing back as {account.Dn} under {root}");
            MonitoredSearch filter = new()
            {
                Name = "write-back-test",
                BaseDn = root,
                Url = "https://receiver.test/write-back",
                Workers = 2,
            };
            options.WriterAccount = account;
            options.Filters = [filter];

            byte[] key = RequestSigner.DecodeSeed(options.Rest.Seed);
            LdapConnectionFactory factory = new(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance);
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using LdapConnectionPool pool = new(MsOptions.Create(options), factory, TimeProvider.System,
                new TestOutputLogger<LdapConnectionPool>(output), metrics);
            Queue<string> scripts = new();
            Receiver receiver = new(key, scripts);
            RecordingLogger log = new(output);
            RestHandler handler = new(filter, receiver, new RequestSigner(key, TimeProvider.System), options, log, metrics, pool);

            using LdapConnection reader = await factory.CreateBoundConnectionAsync(ct);
            try
            {
                LdapAttributeSet ou = [];
                ou.Add(new LdapAttribute("objectClass", "organizationalUnit"));
                await reader.AddAsync(new LdapEntry(root, ou), ct);

                // 1: create, change and rename, all applied.
                scripts.Enqueue($"""
                    version: 1

                    dn: {people}
                    changetype: add
                    objectClass: organizationalUnit
                    ou: people

                    dn: {item}
                    changetype: add
                    objectClass: organizationalRole
                    cn: item
                    description: first

                    # folded and multi-valued
                    dn: {item}
                    changetype: modify
                    replace: description
                    description: {marker}
                    -
                    add: telephoneNumber
                    telephoneNumber: +372 555
                     0100
                    telephoneNumber: +372 555 0101
                    -

                    dn: {item}
                    changetype: modrdn
                    newrdn: cn=item-renamed
                    deleteoldrdn: 1
                    """);
                await handler.HandleAsync(Event(item), ct);

                Assert.False(await ExistsAsync(reader, item, ct));
                LdapEntry entry = await reader.ReadAsync(renamed, ["description", "telephoneNumber", "cn"], ct);
                Assert.Equal(marker, entry.Get("description").StringValue);
                Assert.Equal(["+372 555 0101", "+372 5550100"], entry.Get("telephoneNumber").StringValueArray.Order(StringComparer.Ordinal)); // the fold drops one space
                Assert.Equal(["item-renamed"], entry.Get("cn").StringValueArray); // deleteoldrdn removed "item"

                // 2: a base64 value is applied; a record eDirectory refuses fails alone, and the one after it is still applied.
                string text = "jürgen ✓";
                scripts.Enqueue($"""
                    dn: {renamed}
                    changetype: modify
                    replace: description
                    description:: {Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}
                    -

                    dn: cn=missing,{people}
                    changetype: modify
                    replace: description
                    description: {marker}
                    -

                    dn: {renamed}
                    changetype: modify
                    add: telephoneNumber
                    telephoneNumber: +372 555 0102
                    -
                    """);
                await handler.HandleAsync(Event(renamed), ct);

                Assert.Contains("+372 555 0102", (await reader.ReadAsync(renamed, ["telephoneNumber"], ct)).Get("telephoneNumber").StringValueArray);
                Assert.Equal(text, (await reader.ReadAsync(renamed, ["description"], ct)).Get("description").StringValue);
                Assert.Equal(1, capture.Sum("beryllium.writeback.records", ("outcome", "failed")));

                // 3: delete, on the same connection as before.
                scripts.Enqueue($"""
                    dn: {renamed}
                    changetype: delete

                    dn: {people}
                    changetype: delete
                    """);
                await handler.HandleAsync(Event(renamed), ct);

                Assert.False(await ExistsAsync(reader, people, ct));
                Assert.Equal(8, capture.Sum("beryllium.writeback.records", ("outcome", "applied")));
                Assert.Equal((account.Dn!, 0, 1), Assert.Single(pool.Snapshot()));
                Assert.Empty(capture.Recorded("beryllium.ldap.pool.reconnects"));
                Assert.Empty(capture.Recorded("beryllium.writeback.refused"));
                Assert.Equal(3, receiver.Requests);

                // An unsigned answer is not applied.
                scripts.Enqueue($"dn: {root}\nchangetype: delete\n");
                receiver.Sign = false;
                await handler.HandleAsync(Event(root), ct);
                Assert.True(await ExistsAsync(reader, root, ct));
                Assert.Equal(1, capture.Sum("beryllium.writeback.refused", ("reason", "unsigned")));

                Assert.DoesNotContain(log.Lines, l => l.Contains(marker, StringComparison.Ordinal) || l.Contains(text, StringComparison.Ordinal));
                Assert.Contains(log.Lines, l => l.Contains("record 2 at line 7", StringComparison.Ordinal));
            }
            finally
            {
                await LiveDirectory.DeleteTreeAsync(reader, root, output);
            }
        }

        private static DirectoryChangeEvent Event(string dn) =>
            new("write-back-test", DirectoryChangeType.Modify, dn, null, DateTimeOffset.UtcNow, [])
            {
                EventType = "AddValue",
                EventId = "0.0.0",
                DeliveryId = Guid.NewGuid(),
            };

        private static async Task<bool> ExistsAsync(LdapConnection connection, string dn, CancellationToken ct)
        {
            try
            {
                await connection.ReadAsync(dn, ["1.1"], ct);
                return true;
            }
            catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchObject)
            {
                return false;
            }
        }

        /// <summary>The receiver: answers each POST with the next script, signed over the request's delivery id.</summary>
        private sealed class Receiver(byte[] key, Queue<string> scripts) : HttpMessageHandler, IHttpClientFactory
        {
            public bool Sign { get; set; } = true;

            public int Requests { get; private set; }

            public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                this.Requests++;
                Guid deliveryId = Guid.Parse(request.Headers.GetValues(BerylliumSignature.DeliveryIdHeader).Single());
                byte[] body = Encoding.UTF8.GetBytes(scripts.Dequeue());
                HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/ldif");
                if (this.Sign)
                {
                    (string timestamp, string signature) = BerylliumSignature.Sign(key, deliveryId, body, DateTimeOffset.UtcNow);
                    response.Headers.Add(BerylliumSignature.TimestampHeader, timestamp);
                    response.Headers.Add(BerylliumSignature.SignatureHeader, signature);
                }
                return Task.FromResult(response);
            }
        }

        /// <summary>Keeps the handler's log lines, and shows them in the test output.</summary>
        private sealed class RecordingLogger(ITestOutputHelper? output) : ILogger<RestHandler>
        {
            private readonly TestOutputLogger<RestHandler> _output = new(output);

            public List<string> Lines { get; } = [];

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (this.Lines)
                {
                    this.Lines.Add($"[{logLevel}] {formatter(state, exception)}");
                }
                this._output.Log(logLevel, eventId, state, exception, formatter);
            }
        }
    }
}