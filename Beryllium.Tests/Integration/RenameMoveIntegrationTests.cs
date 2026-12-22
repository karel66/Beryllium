using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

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
        private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(15);

        [Fact]
        public async Task Create_rename_move_and_delete_are_reported_live()
        {
            await using LiveContainer live = LiveContainer.Prepare();

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;

            string root = live.Root;
            string ouA = $"ou=a,{root}", ouB = $"ou=b,{root}";
            string created = $"cn=item,{ouA}";
            string renamed = $"cn=item-renamed,{ouA}";
            string moved = $"cn=item-renamed,{ouB}";

            BerylliumOptions options = live.Options;
            options.Filters =
            [
                new FilterOptions
                {
                    Name = "rename-move-test",
                    BaseDn = root,
                    Scope = SearchScope.Subtree,
                    ObjectClass = ["organizationalRole"],
                },
            ];

            CapturingHandler handler = new();
            EventMonitor monitor = new(options, live.Factory,
                new DelegateHandlerFactory(handler),
                new TestOutputLogger<EventMonitor>(output));

            await live.CreateAsync(ct);
            LdapConnection admin = live.Admin;

            // Containers exist before the monitor starts, so its baseline is empty.
            await AddAsync(admin, ouA, "organizationalUnit", ct);
            await AddAsync(admin, ouB, "organizationalUnit", ct);

            await using IAsyncDisposable running = await LiveContainer.StartAsync(monitor, ct);

            // Create
            await AddAsync(admin, created, "organizationalRole", ct);
            DirectoryChangeEvent add = await handler.WaitForAsync(e => e.ChangeType == DirectoryChangeType.Add && Same(e.Dn, created), EventTimeout, ct);
            Report(output, "create", add);
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct);

            // Rename (same container)
            await admin.RenameAsync(created, "cn=item-renamed", true, ct);
            DirectoryChangeEvent rename = await handler.WaitForAsync(e => e.ChangeType == DirectoryChangeType.ModDn && Same(e.Dn, renamed), EventTimeout, ct);
            Report(output, "rename", rename);
            Assert.Equal(created, rename.PreviousDn, DN.Comparer);
            Assert.Equal("RenameEntry", rename.EventType);
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct);

            // Move (same RDN, other container)
            await admin.RenameAsync(renamed, "cn=item-renamed", ouB, true, ct);
            DirectoryChangeEvent move = await handler.WaitForAsync(e => e.ChangeType == DirectoryChangeType.ModDn && Same(e.Dn, moved), EventTimeout, ct);
            Report(output, "move", move);
            Assert.Equal(renamed, move.PreviousDn, DN.Comparer);
            Assert.Equal("MoveSourceEntry", move.EventType);
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct);

            // Delete
            await LiveDirectory.DeleteAsync(admin, moved, ct);
            DirectoryChangeEvent delete = await handler.WaitForAsync(e => e.ChangeType == DirectoryChangeType.Delete && Same(e.Dn, moved), EventTimeout, ct);
            Report(output, "delete", delete);

            Assert.Equal("CreateEntry", add.EventType);
            Assert.Equal("DeleteEntry", delete.EventType);

            // A move must not also show up as a delete of the old DN or an add of the new one.
            Assert.DoesNotContain(handler.Received, e => e.ChangeType == DirectoryChangeType.Delete && Same(e.Dn, renamed));
            Assert.DoesNotContain(handler.Received, e => e.ChangeType == DirectoryChangeType.Add && Same(e.Dn, moved));

            // Nor as the removal of the entry's values from the old DN, which eDirectory sends after the move.
            Assert.DoesNotContain(handler.Received, e => Same(e.Dn, renamed) && e.EventType == "DeleteValue"
                && e.AttributeChanges.Any(static a => a.Attribute.Equals("GUID", StringComparison.OrdinalIgnoreCase)));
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