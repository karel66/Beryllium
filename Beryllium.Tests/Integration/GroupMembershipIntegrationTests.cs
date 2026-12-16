using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Http;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Novell.Directory.Ldap;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Beryllium.Tests.Integration
{
    /// <summary>
    /// The users filter with <see cref="GroupMembershipResponder"/> as its receiver, against a live eDirectory: the
    /// monitor's account changes a user's <c>groupMembership</c>, the monitor reports it, the responder answers with
    /// LDIF, and Beryllium writes it back as the users filter's <c>Account</c>, so the groups' <c>member</c> follows.
    /// It CREATES objects, only inside a temporary container ou=beryllium-test-&lt;id&gt; under
    /// IntegrationTest:TempParentDn (default o=org), which it removes again. Needs a users filter in Beryllium:Filters
    /// whose Account has a User other than the monitor's and a Password, with write rights on the groups.
    /// Runs only when IntegrationTest:Enabled and IntegrationTest:CreateObjects are true.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class GroupMembershipIntegrationTests
    {
        private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan WriteBackTimeout = TimeSpan.FromSeconds(20);

        [Fact]
        public async Task Groups_follow_the_users_groupMembership()
        {
            IConfiguration config = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile("appsettings.Development.json", optional: true)
                .AddUserSecrets<GroupMembershipIntegrationTests>(optional: true)
                .AddEnvironmentVariables()
                .Build();
            IConfigurationSection test = config.GetSection("IntegrationTest");
            Assert.SkipUnless(test.GetValue<bool>("Enabled") && test.GetValue<bool>("CreateObjects"),
                "Creates and deletes objects in a live eDirectory. Set IntegrationTest__Enabled=true and IntegrationTest__CreateObjects=true to run it.");

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;
            string root = $"ou=beryllium-test-{Guid.NewGuid().ToString("N")[..8]},{test["TempParentDn"] ?? "o=org"}";
            string user = $"cn=jane,{root}", staff = $"cn=staff,{root}", admins = $"cn=admins,{root}";

            BerylliumOptions options = new();
            config.GetSection(BerylliumOptions.SectionName).Bind(options);
            options.PersistPendingEvents = false; // a test run must not leave or replay events in the service's folder
            Credentials? account = options.Filters.FirstOrDefault(static f => f.Name == "users")?.Account;
            Assert.True(account is { Dn: not null, Password: not null } && !DN.Comparer.Equals(account.Dn, options.Credentials?.Dn),
                "Needs a filter \"users\" in Beryllium:Filters whose Account has a User other than Beryllium:Credentials and a Password.");
            output?.WriteLine($"Changes made as {options.Credentials?.Dn}, written back as {account!.Dn}, under {root}");

            MonitoredSearch filter = new()
            {
                Name = "users",
                BaseDn = root,
                Scope = SearchScope.Subtree,
                Filter = "(objectClass=inetOrgPerson)",
                Attributes = [GroupMembershipResponder.Attribute],
                Url = "https://receiver.test/users",
                Account = account,
            };
            options.Filters = [filter];

            byte[] key = RequestSigner.DecodeSeed(options.Rest.Seed);
            LdapConnectionFactory factory = new(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance);
            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using LdapConnectionPool pool = new(MsOptions.Create(options), factory, TimeProvider.System,
                new TestOutputLogger<LdapConnectionPool>(output), metrics);
            GroupMembershipResponder responder = new(key, TimeProvider.System);
            RestHandler handler = new(filter, responder, new RequestSigner(key, TimeProvider.System), options,
                new TestOutputLogger<RestHandler>(output), metrics, pool);
            EventMonitor monitor = new(options, factory, new SingleHandlerFactory(handler), NullLogger<EventMonitor>.Instance);

            using LdapConnection admin = await factory.CreateBoundConnectionAsync(ct);
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? run = null;
            try
            {
                await AddAsync(admin, root, ct, ("objectClass", "organizationalUnit"));
                await AddAsync(admin, user, ct, ("objectClass", "inetOrgPerson"), ("sn", "Doe"));
                await AddAsync(admin, staff, ct, ("objectClass", "groupOfNames"));
                await AddAsync(admin, admins, ct, ("objectClass", "groupOfNames"));

                run = monitor.RunAsync(stop.Token);
                await monitor.Ready.WaitAsync(ReadyTimeout, ct);

                // Joining two groups: each AddValue is its own event and its own script.
                await ModifyAsync(admin, user, ct, new LdapModification(LdapModification.Add,
                    new LdapAttribute(GroupMembershipResponder.Attribute, [staff, admins])));
                await WaitForAsync(admin, staff, user, isMember: true, ct);
                await WaitForAsync(admin, admins, user, isMember: true, ct);

                // Leaving one: DeleteValue names the group; the member goes.
                await ModifyAsync(admin, user, ct, new LdapModification(LdapModification.Delete,
                    new LdapAttribute(GroupMembershipResponder.Attribute, admins)));
                await WaitForAsync(admin, admins, user, isMember: false, ct);
                Assert.True(await IsMemberAsync(admin, staff, user, ct));

                Assert.Equal(0, responder.Refused);
                Assert.Equal(3, capture.Sum("beryllium.writeback.records", ("outcome", "applied")));
                Assert.Empty(capture.Recorded("beryllium.writeback.refused"));
                Assert.Equal(0, capture.Sum("beryllium.writeback.records", ("outcome", "failed")));
            }
            finally
            {
                await stop.CancelAsync();
                if (run is not null)
                {
                    try
                    {
                        await run;
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
                foreach (string script in responder.Scripts)
                {
                    output?.WriteLine("Answered:\n" + script);
                }
                await LiveDirectory.DeleteTreeAsync(admin, root, output);
            }
        }

        private static async Task WaitForAsync(LdapConnection connection, string group, string user, bool isMember, CancellationToken ct)
        {
            DateTimeOffset until = DateTimeOffset.UtcNow + WriteBackTimeout;
            while (await IsMemberAsync(connection, group, user, ct) != isMember)
            {
                Assert.True(DateTimeOffset.UtcNow < until, $"{user} is {(isMember ? "still not" : "still")} a member of {group} after {WriteBackTimeout.TotalSeconds} s.");
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }
        }

        private static async Task<bool> IsMemberAsync(LdapConnection connection, string group, string user, CancellationToken ct)
        {
            LdapEntry entry = await connection.ReadAsync(group, ["member"], ct);
            LdapAttribute? member = entry.GetAttributeSet().TryGetValue("member", out LdapAttribute? found) ? found : null;
            return member is not null && member.StringValueArray.Any(m => DN.Comparer.Equals(m, user));
        }

        private static Task ModifyAsync(LdapConnection connection, string dn, CancellationToken ct, params LdapModification[] modifications) =>
            connection.ModifyAsync(dn, modifications, ct);

        private static Task AddAsync(LdapConnection connection, string dn, CancellationToken ct, params (string Name, string Value)[] values)
        {
            string rdn = DN.FirstRdn(dn);
            int eq = rdn.IndexOf('=');
            LdapAttributeSet attributes = [new LdapAttribute(rdn[..eq], rdn[(eq + 1)..])];
            foreach ((string name, string value) in values)
            {
                attributes.Add(new LdapAttribute(name, value));
            }
            return connection.AddAsync(new LdapEntry(dn, attributes), ct);
        }
    }
}