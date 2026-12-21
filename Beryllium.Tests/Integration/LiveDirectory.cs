using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;

using Novell.Directory.Ldap;

namespace Beryllium.Tests.Integration
{
    /// <summary>What the live tests share: the settings they run with, and deleting what they created.</summary>
    internal static class LiveDirectory
    {
        /// <summary>
        /// xUnit collection of every class that uses the live directory, so they run one at a time: the leftover
        /// cleanup must never see (and delete) the container of a test that is still running.
        /// </summary>
        public const string Collection = "Live directory";

        /// <summary>The configuration section with the live tests' own settings.</summary>
        public const string Section = "IntegrationTest";

        /// <summary>The service's appsettings.json, then its Development settings, user secrets and environment variables.</summary>
        public static IConfigurationRoot Configuration()
        {
            return new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile("appsettings.Development.json", optional: true)
                .AddUserSecrets(typeof(LiveDirectory).Assembly, optional: true)
                .AddEnvironmentVariables()
                .Build();
        }

        /// <summary>The service's settings, without its spool: a test run must not leave or replay events in the service's folder.</summary>
        public static BerylliumOptions ServiceOptions(IConfiguration config)
        {
            BerylliumOptions options = new();
            config.GetSection(BerylliumOptions.SectionName).Bind(options);
            options.PersistPendingEvents = false;
            return options;
        }

        /// <summary>The entry the temporary containers are created under.</summary>
        public static string TempParent(IConfiguration config)
        {
            return config.GetSection(Section)["TempParentDn"] ?? "o=org";
        }

        /// <summary>
        /// Deletes an entry, retrying while eDirectory answers Busy (51). eDirectory finishes a move in the
        /// background and refuses to delete the moved object, or the containers involved, until it is done.
        /// </summary>
        public static async Task DeleteAsync(LdapConnection connection, string dn, CancellationToken ct, int attempts = 30)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await connection.DeleteAsync(dn, ct);
                    return;
                }
                catch (LdapException ex) when (ex.ResultCode == LdapException.Busy && attempt < attempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }
            }
        }

        /// <summary>Deletes <paramref name="root"/> and everything under it, deepest entries first. Missing entries are fine.</summary>
        public static async Task DeleteTreeAsync(LdapConnection connection, string root, ITestOutputHelper? output)
        {
            List<string> dns = [];
            try
            {
                ILdapSearchResults results = await connection.SearchAsync(root, LdapConnection.ScopeSub, "(objectClass=*)", ["1.1"],
                    false, LdapConnectionFactory.SearchConstraints, CancellationToken.None);
                while (await results.HasMoreAsync(CancellationToken.None))
                {
                    try { dns.Add((await results.NextAsync(CancellationToken.None)).Dn); }
                    catch (LdapReferralException) { }
                }
            }
            catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchObject)
            {
                return;
            }

            foreach (string dn in dns.OrderByDescending(Depth))
            {
                try { await DeleteAsync(connection, dn, CancellationToken.None); }
                catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchObject) { }
                catch (LdapException ex) { output?.WriteLine($"Cleanup: could not delete {dn}: {ex.ResultCode} {ex.Message}"); }
            }
        }

        private static int Depth(string dn)
        {
            int depth = 0;
            for (string? d = dn; d is not null; d = DN.Parent(d))
            {
                depth++;
            }

            return depth;
        }
    }
}