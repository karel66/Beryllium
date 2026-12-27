using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;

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
            await using LiveContainer live = LiveContainer.Prepare();

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;
            string root = live.Root;
            string people = $"ou=people,{root}";
            string item = $"cn=item,{people}", renamed = $"cn=item-renamed,{people}";
            string marker = $"wb-value-{live.Id}"; // must never reach the log

            BerylliumOptions options = live.Options;
            Credentials account = live.Settings.GetSection("WriteBackAccount").Get<Credentials>() is { Dn: not null } configured
                ? configured
                : options.Credentials ?? throw new InvalidOperationException("Needs Beryllium:Credentials or IntegrationTest:WriteBackAccount.");
            output?.WriteLine($"Writing back as {account.Dn} under {root}");
            DriverOptions driver = new()
            {
                Name = "write-back-test",
                Filter = { BaseDn = root },
                HandlerAssembly = TestPlugin.Assembly,
                HandlerClass = TestPlugin.Class,
                Workers = 2,
            };
            options.WriterAccount = account;
            options.Drivers = [driver];

            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using LdapConnectionPool pool = new(options, live.Factory, TimeProvider.System,
                new TestOutputLogger<LdapConnectionPool>(output), metrics);
            Queue<HandlerResponse> responses = new();
            ScriptedHandler scripted = new((_, _) => Task.FromResult<HandlerResponse?>(responses.Dequeue()));
            RecordingLogger<PluginFilterHandler> log = new(new TestOutputLogger<PluginFilterHandler>(output));
            PluginFilterHandler handler = new(driver, scripted, options, log, metrics, pool);

            await live.CreateAsync(ct);
            LdapConnection admin = live.Admin;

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

            Assert.False(await ExistsAsync(admin, item, ct));
            LdapEntry entry = await admin.ReadAsync(renamed, ["description", "telephoneNumber", "cn"], ct);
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

            Assert.Contains("+372 555 0102", (await admin.ReadAsync(renamed, ["telephoneNumber"], ct)).Get("telephoneNumber").StringValueArray);
            Assert.Equal(text, (await admin.ReadAsync(renamed, ["description"], ct)).Get("description").StringValue);
            Assert.Equal(1, capture.Sum("beryllium.writeback.records", ("outcome", "failed")));

            // 3: delete, on the same connection as before.
            responses.Enqueue(new HandlerResponse(new DeleteEntry(renamed), new DeleteEntry(people)));
            await handler.HandleAsync(Event(renamed), ct);

            Assert.False(await ExistsAsync(admin, people, ct));
            Assert.Equal(8, capture.Sum("beryllium.writeback.records", ("outcome", "applied")));
            Assert.Equal((Account: account.Dn!, Busy: 0, Idle: 1), pool.Snapshot());
            Assert.Empty(capture.Recorded("beryllium.ldap.pool.reconnects"));
            Assert.Empty(capture.Recorded("beryllium.writeback.refused"));
            Assert.Equal(3, scripted.Calls);

            Assert.DoesNotContain(log.Lines, l => l.Message.Contains(marker, StringComparison.Ordinal) || l.Message.Contains(text, StringComparison.Ordinal));
            Assert.Contains(log.Lines, l => l.Message.Contains("record 2 (cn=missing,", StringComparison.Ordinal));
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
    }
}