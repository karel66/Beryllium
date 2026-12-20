using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Novell.Directory.Ldap;

namespace Beryllium.Tests.Integration
{
    /// <summary>
    /// Maintenance, not a test: deletes temporary ou=beryllium-test-* containers (and their contents) that a crashed
    /// or failed live test left directly under IntegrationTest:TempParentDn (default o=org). Nothing else is touched.
    /// Runs only when IntegrationTest:CleanupLeftovers is true.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class LeftoverCleanupTests
    {
        [Fact]
        public async Task Delete_leftover_test_containers()
        {
            IConfigurationRoot config = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile("appsettings.Development.json", optional: true)
                .AddUserSecrets<LeftoverCleanupTests>(optional: true)
                .AddEnvironmentVariables()
                .Build();

            IConfigurationSection test = config.GetSection("IntegrationTest");
            Assert.SkipUnless(test.GetValue<bool>("CleanupLeftovers"),
                "Deletes leftover ou=beryllium-test-* containers. Set IntegrationTest__CleanupLeftovers=true to run it.");

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;
            string parent = test["TempParentDn"] ?? "o=org";

            BerylliumOptions options = new();
            config.GetSection(BerylliumOptions.SectionName).Bind(options);
            LdapConnectionFactory factory = new(options, NullLogger<LdapConnectionFactory>.Instance);
            using LdapConnection connection = await factory.CreateBoundConnectionAsync(ct);

            List<string> leftovers = [];
            ILdapSearchResults results = await connection.SearchAsync(parent, LdapConnection.ScopeOne, "(ou=beryllium-test-*)", ["1.1"],
                false, LdapConnectionFactory.SearchConstraints, ct);
            while (await results.HasMoreAsync(ct))
            {
                try { leftovers.Add((await results.NextAsync(ct)).Dn); }
                catch (LdapReferralException) { }
            }

            output?.WriteLine(leftovers.Count == 0 ? $"No leftovers under {parent}." : $"Deleting {leftovers.Count}: {string.Join("; ", leftovers)}");
            foreach (string root in leftovers)
            {
                await LiveDirectory.DeleteTreeAsync(connection, root, output);
            }

            // Check only the containers found above. (The live tests share a collection with this class, so none runs
            // at the same time and creates a new container in between.)
            List<string> remaining = [];
            foreach (string root in leftovers)
            {
                try
                {
                    ILdapSearchResults check = await connection.SearchAsync(root, LdapConnection.ScopeBase, "(objectClass=*)", ["1.1"],
                        false, LdapConnectionFactory.SearchConstraints, ct);
                    while (await check.HasMoreAsync(ct))
                    {
                        try { await check.NextAsync(ct); remaining.Add(root); }
                        catch (LdapReferralException) { }
                    }
                }
                catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchObject)
                {
                }
            }
            Assert.Empty(remaining);
        }
    }
}