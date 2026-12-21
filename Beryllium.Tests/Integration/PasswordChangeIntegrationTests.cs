using System.Security.Cryptography;
using System.Text.Json;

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
    /// End-to-end test of password changes against a live eDirectory. It CREATES a throwaway user in a temporary
    /// container ou=beryllium-test-&lt;id&gt; under IntegrationTest:TempParentDn (default o=org), sets a random
    /// password on it twice as the bind account, and deletes everything afterwards. No existing account is touched.
    /// It checks that each change is reported as PasswordChange and that no password value appears in any reported change.
    ///
    /// Runs only when both IntegrationTest:Enabled and IntegrationTest:CreateObjects are true.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class PasswordChangeIntegrationTests
    {
        private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(15);

        [Fact]
        public async Task Password_changes_are_reported_and_never_reveal_the_password()
        {
            IConfigurationRoot config = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile("appsettings.Development.json", optional: true)
                .AddUserSecrets<PasswordChangeIntegrationTests>(optional: true)
                .AddEnvironmentVariables()
                .Build();

            IConfigurationSection test = config.GetSection("IntegrationTest");
            Assert.SkipUnless(test.GetValue<bool>("Enabled") && test.GetValue<bool>("CreateObjects"),
                "Creates a throwaway user in a live eDirectory. Set IntegrationTest__Enabled=true and IntegrationTest__CreateObjects=true to run it.");

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;

            string id = Guid.NewGuid().ToString("N")[..8];
            string parent = test["TempParentDn"] ?? "o=org";
            string root = $"ou=beryllium-test-{id},{parent}";
            string user = $"cn=pwtest-{id},{root}";
            string firstPassword = NewPassword(), secondPassword = NewPassword();

            BerylliumOptions options = new();
            config.GetSection(BerylliumOptions.SectionName).Bind(options);
            options.PersistPendingEvents = false; // a test run must not leave or replay events in the service's folder
            options.Filters =
            [
                new MonitoredSearch
                {
                    Name = "password-test",
                    BaseDn = root,
                    Scope = SearchScope.Subtree,
                    LdapFilter = "(objectClass=inetOrgPerson)",
                },
            ];

            LdapConnectionFactory factory = new(options, NullLogger<LdapConnectionFactory>.Instance);
            CapturingHandler handler = new();
            EventMonitor monitor = new(options, factory,
                new SingleHandlerFactory(handler),
                new TestOutputLogger<EventMonitor>(output));

            using LdapConnection writer = await factory.CreateBoundConnectionAsync(ct);
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? run = null;
            try
            {
                await writer.AddAsync(new LdapEntry(root,
                [
                    new LdapAttribute("objectClass", "organizationalUnit"),
                    new LdapAttribute("ou", $"beryllium-test-{id}"),
                ]), ct);
                await writer.AddAsync(new LdapEntry(user,
                [
                    new LdapAttribute("objectClass", "inetOrgPerson"),
                    new LdapAttribute("cn", $"pwtest-{id}"),
                    new LdapAttribute("sn", "pwtest"),
                ]), ct);

                run = monitor.RunAsync(stop.Token);
                await monitor.Ready.WaitAsync(ReadyTimeout, ct);

                // 1. Set the first password (the user has none yet).
                await SetPasswordAsync(writer, user, firstPassword, ct);
                DirectoryChangeEvent first = await handler.WaitForAsync(e => e.ChangeType == DirectoryChangeType.PasswordChange && Same(e.Dn, user), EventTimeout, ct);
                Report(output, "set password", first);
                Assert.Equal(options.Credentials?.Dn, first.Perpetrator, ignoreCase: true);
                await Task.Delay(TimeSpan.FromSeconds(1.5), ct);

                // 2. Replace it.
                await SetPasswordAsync(writer, user, secondPassword, ct);
                DirectoryChangeEvent second = await handler.WaitForAsync(e => e.ChangeType == DirectoryChangeType.PasswordChange && Same(e.Dn, user), EventTimeout, ct);
                Report(output, "change password", second);

                // Let anything else caused by the changes arrive, then check nothing reveals a password.
                await Task.Delay(TimeSpan.FromSeconds(4), ct);
                IReadOnlyList<DirectoryChangeEvent> all = handler.Received;
                foreach (DirectoryChangeEvent other in all.Where(e => e != first && e != second))
                {
                    Report(output, "other", other);
                }

                string serialized = JsonSerializer.Serialize(all);
                Assert.DoesNotContain(firstPassword, serialized);
                Assert.DoesNotContain(secondPassword, serialized);
                Assert.All([first, second], e => Assert.Equal("ChangePassword", e.EventType));
                // Key and password value events are never reported.
                Assert.DoesNotContain(all, e => e.AttributeChanges.Any(a => IsPasswordAttribute(options, a.Attribute)));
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

        private static Task SetPasswordAsync(LdapConnection connection, string dn, string password, CancellationToken ct) =>
            connection.ModifyAsync(dn, new LdapModification(LdapModification.Replace, new LdapAttribute("userPassword", password)), ct);

        /// <summary>Random throwaway password with upper, lower, digit and symbol, for a user deleted at the end of the test.</summary>
        private static string NewPassword() =>
            "Tst!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant() + "Q7";

        private static bool IsPasswordAttribute(BerylliumOptions options, string? attribute) =>
            attribute is not null && options.EffectivePasswordAttributes.Contains(attribute, StringComparer.OrdinalIgnoreCase);

        private static bool Same(string a, string b) => DN.Comparer.Equals(a, b);

        private static void Report(ITestOutputHelper? output, string step, DirectoryChangeEvent e) =>
            output?.WriteLine($"{step}: {CapturingHandler.Describe(e)} by {e.Perpetrator} ts={e.EventId}");
    }
}