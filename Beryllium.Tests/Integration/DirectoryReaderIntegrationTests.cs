using System.Security.Cryptography;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Tests.Integration
{
    /// <summary>
    /// <see cref="IDirectoryReader"/> against a live eDirectory, called by a handler from the monitor's own pipeline:
    /// when the <c>CreateEntry</c> change of a new user arrives, the handler reads the user and a group,
    /// as the <c>WriterAccount</c> over the write-back pool. It CREATES objects, only inside a temporary container
    /// ou=beryllium-test-&lt;id&gt; under IntegrationTest:TempParentDn (default o=org), which it removes again. Needs
    /// Beryllium:WriterAccount with a User other than the monitor's and a Password, with read rights on the container.
    /// Runs only when IntegrationTest:Enabled and IntegrationTest:CreateObjects are true.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class DirectoryReaderIntegrationTests
    {
        private static readonly TimeSpan ChangeTimeout = TimeSpan.FromSeconds(30);

        [Fact]
        public async Task A_handler_reads_the_new_entry_and_another_one_when_its_CreateEntry_change_arrives()
        {
            await using LiveContainer live = LiveContainer.Prepare();

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;
            string root = live.Root;
            string user = $"cn=jane,{root}", group = $"cn=staff,{root}";
            string password = "Tst!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant() + "Q7";

            BerylliumOptions options = live.Options;
            Credentials? account = options.WriterAccount;
            Assert.True(account is { Dn: not null, Password: not null } && !DN.Comparer.Equals(account.Dn, options.Credentials?.Dn),
                "Needs Beryllium:WriterAccount with a User other than Beryllium:Credentials and a Password.");
            output?.WriteLine($"Changes made as {options.Credentials?.Dn}, read as {account!.Dn}, under {root}");

            FilterOptions filter = new()
            {
                Name = "users",
                BaseDn = root,
                Scope = SearchScope.Subtree,
                ObjectClass = ["inetOrgPerson"],
                HandlerAssembly = TestPlugin.Assembly,
                HandlerClass = TestPlugin.Class,
            };
            options.Filters = [filter];

            using BerylliumMetrics metrics = new();
            using LdapConnectionPool pool = new(options, live.Factory, TimeProvider.System,
                new TestOutputLogger<LdapConnectionPool>(output), metrics);
            DirectoryReader reader = new(pool, options);
            TaskCompletionSource<Reads> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ScriptedHandler scripted = new(async (change, token) =>
            {
                if (change.ChangeType == DirectoryChangeType.Add && DN.Comparer.Equals(change.Dn, user))
                {
                    try
                    {
                        done.TrySetResult(new Reads(
                            await reader.ReadEntryAsync(change.Dn, null, token),
                            await reader.ReadEntryAsync(change.Dn, ["GUID", "userPassword", "sn"], token),
                            await reader.ReadEntryAsync(group, ["member"], token),
                            await reader.ReadEntryAsync($"cn=nobody,{root}", null, token),
                            await Record(() => reader.ReadEntryAsync("not a dn", null, token))));
                    }
                    catch (Exception ex)
                    {
                        done.TrySetException(ex);
                    }
                }
                return null;
            });
            PluginFilterHandler handler = new(filter, scripted, options, new TestOutputLogger<PluginFilterHandler>(output), metrics, pool);
            EventMonitor monitor = new(options, live.Factory, new DelegateHandlerFactory(handler), new TestOutputLogger<EventMonitor>(output));

            await live.CreateAsync(ct);
            LdapConnection admin = live.Admin;
            await using IAsyncDisposable running = await LiveContainer.StartAsync(monitor, ct);

            // The group first, so it exists when the user's CreateEntry is handled (it may not list the user yet).
            await admin.AddAsync(new LdapEntry(group, [new LdapAttribute("objectClass", "groupOfNames"), new LdapAttribute("cn", "staff")]), ct);
            await admin.AddAsync(new LdapEntry(user,
            [
                new LdapAttribute("objectClass", "inetOrgPerson"),
                new LdapAttribute("cn", "jane"),
                new LdapAttribute("sn", "Doe"),
                new LdapAttribute("mail", "jane@beryllium.test"),
                new LdapAttribute("telephoneNumber", ["+372 555 0100", "+372 555 0101"]),
                new LdapAttribute("userPassword", password),
            ]), ct);
            await admin.ModifyAsync(group, new LdapModification(LdapModification.Add, new LdapAttribute("member", user)), ct);

            Reads reads = await done.Task.WaitAsync(ChangeTimeout, ct);
            output?.WriteLine($"All attributes at CreateEntry: {string.Join(", ", reads.All!.Attributes.Keys.Order(StringComparer.OrdinalIgnoreCase))}");

            // Everything the entry was created with is there when its CreateEntry change is handled.
            Assert.NotNull(reads.All);
            Assert.True(DN.Comparer.Equals(user, reads.All.Dn));
            Assert.Equal("Doe", reads.All.GetString("sn"));
            Assert.Equal("jane@beryllium.test", reads.All.GetString("mail"));
            Assert.Equal(["+372 555 0100", "+372 555 0101"], reads.All.GetStrings("telephoneNumber").Order(StringComparer.Ordinal));
            Assert.False(reads.All.Has("GUID")); // operational: only when named

            // GUID, named, comes as 16 bytes; the password does not come, named or not.
            Assert.Equal(16, Assert.Single(reads.Named!.GetBytes("GUID")).Length);
            Assert.Equal("Doe", reads.Named.GetString("sn"));
            foreach (DirectoryEntry entry in new[] { reads.All, reads.Named })
            {
                Assert.DoesNotContain(entry.Attributes.Keys, static k => k.StartsWith("userPassword", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(entry.Attributes.Values.SelectMany(static v => v), v => System.Text.Encoding.UTF8.GetString(v).Contains(password, StringComparison.Ordinal));
            }

            // Another entry, a missing one, and a DN the server refuses.
            Assert.NotNull(reads.Group);
            Assert.Null(reads.Missing);
            DirectoryReadException refused = Assert.IsType<DirectoryReadException>(reads.BadDn);
            output?.WriteLine($"Bad DN: {refused.ResultCode} {refused.Message}");
        }

        private static async Task<Exception?> Record(Func<Task> read)
        {
            try
            {
                await read();
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ex;
            }
        }

        private sealed record Reads(DirectoryEntry? All, DirectoryEntry? Named, DirectoryEntry? Group, DirectoryEntry? Missing, Exception? BadDn);
    }
}