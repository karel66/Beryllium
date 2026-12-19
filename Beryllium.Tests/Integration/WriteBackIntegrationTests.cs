using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Novell.Directory.Ldap;

namespace Beryllium.Tests.Integration
{
    /// <summary>
    /// Write-back against a live eDirectory: a handler returns responses for three events, and Beryllium applies them
    /// through the real connection pool. It CREATES objects, only inside a temporary container
    /// ou=beryllium-test-&lt;id&gt; under IntegrationTest:TempParentDn (default o=org), which it removes again.
    /// The account written as is IntegrationTest:WriteBackAccount (User, Password) when set, otherwise the monitor's
    /// Beryllium:Credentials. Runs only when IntegrationTest:Enabled and IntegrationTest:CreateObjects are true.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class WriteBackIntegrationTests
    {
        [Fact]
        public async Task Returned_responses_are_applied_over_one_pooled_connection()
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
                Assembly = TestPlugin.Name,
                Workers = 2,
            };
            options.WriterAccount = account;
            options.Filters = [filter];

            LdapConnectionFactory factory = new(options, NullLogger<LdapConnectionFactory>.Instance);
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using LdapConnectionPool pool = new(options, factory, TimeProvider.System,
                new TestOutputLogger<LdapConnectionPool>(output), metrics);
            Queue<HandlerResponse> responses = new();
            ScriptedHandler scripted = new((_, _) => Task.FromResult<HandlerResponse?>(responses.Dequeue()));
            RecordingLogger log = new(output);
            PluginFilterHandler handler = new(filter, scripted, options, log, metrics, pool);

            using LdapConnection reader = await factory.CreateBoundConnectionAsync(ct);
            try
            {
                LdapAttributeSet ou = [];
                ou.Add(new LdapAttribute("objectClass", "organizationalUnit"));
                await reader.AddAsync(new LdapEntry(root, ou), ct);

                // 1: create, change and rename, all applied.
                responses.Enqueue(new HandlerResponse(
                    new AddEntry(people, [new EntryAttribute("objectClass", "organizationalUnit"), new EntryAttribute("ou", "people")]),
                    new AddEntry(item, [new EntryAttribute("objectClass", "organizationalRole"), new EntryAttribute("cn", "item"), new EntryAttribute("description", "first")]),
                    new ModifyEntry(item, [
                        AttributeModification.Replace("description", marker),
                        AttributeModification.Add("telephoneNumber", "+372 555 0100", "+372 555 0101"),
                    ]),
                    new RenameEntry(item, "cn=item-renamed", true)));
                await handler.HandleAsync(Event(item), ct);

                Assert.False(await ExistsAsync(reader, item, ct));
                LdapEntry entry = await reader.ReadAsync(renamed, ["description", "telephoneNumber", "cn"], ct);
                Assert.Equal(marker, entry.Get("description").StringValue);
                Assert.Equal(["+372 555 0100", "+372 555 0101"], entry.Get("telephoneNumber").StringValueArray.Order(StringComparer.Ordinal));
                Assert.Equal(["item-renamed"], entry.Get("cn").StringValueArray); // deleteoldrdn removed "item"

                // 2: a UTF-8 value is applied; a record eDirectory refuses fails alone, and the one after it is still applied.
                string text = "jürgen ✓";
                responses.Enqueue(new HandlerResponse(
                    new ModifyEntry(renamed, [AttributeModification.Replace("description", text)]),
                    new ModifyEntry($"cn=missing,{people}", [AttributeModification.Replace("description", marker)]),
                    new ModifyEntry(renamed, [AttributeModification.Add("telephoneNumber", "+372 555 0102")])));
                await handler.HandleAsync(Event(renamed), ct);

                Assert.Contains("+372 555 0102", (await reader.ReadAsync(renamed, ["telephoneNumber"], ct)).Get("telephoneNumber").StringValueArray);
                Assert.Equal(text, (await reader.ReadAsync(renamed, ["description"], ct)).Get("description").StringValue);
                Assert.Equal(1, capture.Sum("beryllium.writeback.records", ("outcome", "failed")));

                // 3: delete, on the same connection as before.
                responses.Enqueue(new HandlerResponse(new DeleteEntry(renamed), new DeleteEntry(people)));
                await handler.HandleAsync(Event(renamed), ct);

                Assert.False(await ExistsAsync(reader, people, ct));
                Assert.Equal(8, capture.Sum("beryllium.writeback.records", ("outcome", "applied")));
                Assert.Equal((account.Dn!, 0, 1), Assert.Single(pool.Snapshot()));
                Assert.Empty(capture.Recorded("beryllium.ldap.pool.reconnects"));
                Assert.Empty(capture.Recorded("beryllium.writeback.refused"));
                Assert.Equal(3, scripted.Calls);

                Assert.DoesNotContain(log.Lines, l => l.Contains(marker, StringComparison.Ordinal) || l.Contains(text, StringComparison.Ordinal));
                Assert.Contains(log.Lines, l => l.Contains("record 2 (cn=missing,", StringComparison.Ordinal));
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

        /// <summary>Keeps the handler's log lines, and shows them in the test output.</summary>
        private sealed class RecordingLogger(ITestOutputHelper? output) : ILogger<PluginFilterHandler>
        {
            private readonly TestOutputLogger<PluginFilterHandler> _output = new(output);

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