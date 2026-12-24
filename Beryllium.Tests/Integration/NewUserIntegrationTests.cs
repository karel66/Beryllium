using System.Globalization;

using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Tests.Integration
{
    /// <summary>
    /// Creates a user named by the next ID of the policy <c>pid</c>, as a handler for new users would, with the policy
    /// and the account the service uses. Unlike the other live tests it LEAVES what it creates: every run adds a user under
    /// IntegrationTest:UsersDn (default ou=users,o=org) and uses up a number of the policy. The user has no password. Needs
    /// cn=pid under Beryllium:IdPolicies:ContainerDn (schema/id-policy-example.ldif), and Beryllium:WriterAccount with a
    /// password and the rights to update the policy and create users. Runs only when IntegrationTest:Enabled and
    /// IntegrationTest:CreateObjects are true.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class NewUserIntegrationTests
    {
        private const string Policy = "pid";

        [Fact]
        public async Task A_new_user_is_named_by_the_next_id_of_the_policy_and_stays()
        {
            // For the settings and the checks that the test may run; its container is never created, so nothing is deleted.
            await using LiveContainer live = LiveContainer.Prepare("Creates a user, and leaves it,");

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;
            BerylliumOptions options = live.Options;
            Assert.True(options.CanIssueIds, "Needs Beryllium:WriterAccount with a Password, and Beryllium:IdPolicies:ContainerDn.");
            string usersDn = live.Settings["UsersDn"] ?? "ou=users,o=org";
            string policyDn = $"cn={Policy},{options.IdPolicies.ContainerDn}";

            using LdapConnection admin = await live.Factory.CreateBoundConnectionAsync(ct);
            await admin.ReadAsync(usersDn, ["1.1"], ct); // before a number is used up
            using LdapConnectionPool pool = new(options, live.Factory, TimeProvider.System, new TestOutputLogger<LdapConnectionPool>(output));
            IdGenerator ids = new(pool, options, new TestOutputLogger<IdGenerator>(output));

            string id = await ids.NextIdAsync(Policy, ct);
            string dn = $"cn={id},{usersDn}";
            LdapEntry user = new(dn,
            [
                new LdapAttribute("objectClass", "inetOrgPerson"),
                new LdapAttribute("cn", id),
                new LdapAttribute("givenName", "Beryllium"),
                new LdapAttribute("sn", "Test"),
                new LdapAttribute("description", $"Created by Beryllium's integration tests, {DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC"),
            ]);
            await pool.ExecuteAsync((connection, token) => connection.AddAsync(user, token), ct);
            output?.WriteLine($"Created {dn}, which stays in the directory");

            LdapEntry created = await admin.ReadAsync(dn, ["cn"], ct);
            Assert.Equal(id, Assert.Single(created.GetAttributeSet().Values).StringValue);
            IdPolicy policy = IdPolicy.Read(Policy, await admin.ReadAsync(policyDn, IdPolicy.Attributes, ct));
            Assert.Equal(id, policy.Format(long.Parse(policy.LastId!, CultureInfo.InvariantCulture)));
        }
    }
}