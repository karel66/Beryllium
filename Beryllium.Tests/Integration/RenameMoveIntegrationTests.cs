using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Novell.Directory.Ldap;

namespace Beryllium.Tests.Integration
{
    /// <summary>
    /// End-to-end test of rename and move against a live eDirectory. It CREATES objects: a temporary container
    /// ou=beryllium-test-&lt;id&gt; under IntegrationTest:TempParentDn (default o=org) with two OUs and one
    /// organizationalRole, which it creates, renames, moves and deletes, then removes the container again.
    /// Nothing outside that container is touched, and the monitor only watches that container.
    ///
    /// Runs only when both IntegrationTest:Enabled and IntegrationTest:CreateObjects are true.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class RenameMoveIntegrationTests
    {
        private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(15);

        [Fact]
        public async Task Create_rename_move_and_delete_are_reported_live()
        {
            IConfigurationRoot config = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile("appsettings.Development.json", optional: true)
                .AddUserSecrets<RenameMoveIntegrationTests>(optional: true)
                .AddEnvironmentVariables()
                .Build();

            IConfigurationSection test = config.GetSection("IntegrationTest");
            Assert.SkipUnless(test.GetValue<bool>("Enabled") && test.GetValue<bool>("CreateObjects"),
                "Creates and deletes objects in a live eDirectory. Set IntegrationTest__Enabled=true and IntegrationTest__CreateObjects=true to run it.");

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;

            string parent = test["TempParentDn"] ?? "o=org";
            string root = $"ou=beryllium-test-{Guid.NewGuid().ToString("N")[..8]},{parent}";
            string ouA = $"ou=a,{root}", ouB = $"ou=b,{root}";
            string created = $"cn=item,{ouA}";
            string renamed = $"cn=item-renamed,{ouA}";
            string moved = $"cn=item-renamed,{ouB}";

            BerylliumOptions options = new();
            config.GetSection(BerylliumOptions.SectionName).Bind(options);
            options.PersistPendingEvents = false; // a test run must not leave or replay events in the service's folder
            options.Filters =
            [
                new MonitoredSearch
                {
                    Name = "rename-move-test",
                    BaseDn = root,
                    Scope = SearchScope.Subtree,
                    LdapFilter = "(objectClass=organizationalRole)",
                },
            ];

            LdapConnectionFactory factory = new(options, NullLogger<LdapConnectionFactory>.Instance);
            CapturingHandler handler = new();
            EventMonitor monitor = new(options, factory,
                new SingleHandlerFactory(handler),
                NullLogger<EventMonitor>.Instance);

            using LdapConnection writer = await factory.CreateBoundConnectionAsync(ct);
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? run = null;
            try
            {
                // Containers exist before the monitor starts, so its baseline is empty.
                await AddAsync(writer, root, "organizationalUnit", ct);
                await AddAsync(writer, ouA, "organizationalUnit", ct);
                await AddAsync(writer, ouB, "organizationalUnit", ct);

                run = monitor.RunAsync(stop.Token);
                await monitor.Ready.WaitAsync(ReadyTimeout, ct);

                // Create
                await AddAsync(writer, created, "organizationalRole", ct);
                DirectoryChangeEvent add = await handler.WaitForAsync(e => e.ChangeType == DirectoryChangeType.Add && Same(e.Dn, created), EventTimeout, ct);
                Report(output, "create", add);
                await Task.Delay(TimeSpan.FromSeconds(1.5), ct);

                // Rename (same container)
                await writer.RenameAsync(created, "cn=item-renamed", true, ct);
                DirectoryChangeEvent rename = await handler.WaitForAsync(e => e.ChangeType == DirectoryChangeType.ModDn && Same(e.Dn, renamed), EventTimeout, ct);
                Report(output, "rename", rename);
                Assert.Equal(created, rename.PreviousDn, DN.Comparer);
                Assert.Equal("RenameEntry", rename.EventType);
                await Task.Delay(TimeSpan.FromSeconds(1.5), ct);

                // Move (same RDN, other container)
                await writer.RenameAsync(renamed, "cn=item-renamed", ouB, true, ct);
                DirectoryChangeEvent move = await handler.WaitForAsync(e => e.ChangeType == DirectoryChangeType.ModDn && Same(e.Dn, moved), EventTimeout, ct);
                Report(output, "move", move);
                Assert.Equal(renamed, move.PreviousDn, DN.Comparer);
                Assert.Equal("MoveSourceEntry", move.EventType);
                await Task.Delay(TimeSpan.FromSeconds(1.5), ct);

                // Delete
                await LiveDirectory.DeleteAsync(writer, moved, ct);
                DirectoryChangeEvent delete = await handler.WaitForAsync(e => e.ChangeType == DirectoryChangeType.Delete && Same(e.Dn, moved), EventTimeout, ct);
                Report(output, "delete", delete);

                Assert.Equal("CreateEntry", add.EventType);
                Assert.Equal("DeleteEntry", delete.EventType);

                // A move must not also show up as a delete of the old DN or an add of the new one.
                Assert.DoesNotContain(handler.Received, e => e.ChangeType == DirectoryChangeType.Delete && Same(e.Dn, renamed));
                Assert.DoesNotContain(handler.Received, e => e.ChangeType == DirectoryChangeType.Add && Same(e.Dn, moved));
            }
            finally
            {
                await stop.CancelAsync();
                if (run is not null)
                {
                    try { await run; } catch (OperationCanceledException) { }
                }

                await LiveDirectory.DeleteTreeAsync(writer, root, output);
            }
        }

        private static bool Same(string a, string b) => DN.Comparer.Equals(a, b);

        private static Task AddAsync(LdapConnection connection, string dn, string objectClass, CancellationToken ct)
        {
            string rdn = DN.FirstRdn(dn);
            int eq = rdn.IndexOf('=');
            LdapAttributeSet attributes =
            [
                new LdapAttribute("objectClass", objectClass),
                new LdapAttribute(rdn[..eq], rdn[(eq + 1)..]),
            ];
            return connection.AddAsync(new LdapEntry(dn, attributes), ct);
        }

        private static void Report(ITestOutputHelper? output, string step, DirectoryChangeEvent e) =>
            output?.WriteLine($"{step}: {CapturingHandler.Describe(e)} ts={e.EventId}");
    }
}