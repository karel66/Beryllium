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
    /// Live test of loopback prevention. It CREATES objects: a temporary container ou=beryllium-test-&lt;id&gt; under
    /// IntegrationTest:TempParentDn (default o=org) holding one organizationalRole. Nothing outside that container is
    /// touched, and the container is deleted afterwards.
    ///
    /// Two filters, "users" and "people", watch the container. The monitor's account (Beryllium:Credentials) changes the
    /// entry's description, and the change must reach both; then Beryllium:WriterAccount, which must differ from it and have
    /// a Password, changes it, and that change must reach neither. Each filter's one worker handles its events in order,
    /// so a third change by the monitor's account, seen by both, shows the writer's change was skipped and not just late.
    ///
    /// Runs only when both IntegrationTest:Enabled and IntegrationTest:CreateObjects are true.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class LoopbackIntegrationTests
    {
        private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(15);

        [Fact]
        public async Task Changes_made_by_the_writer_account_are_reported_to_no_filter()
        {
            IConfigurationRoot config = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile("appsettings.Development.json", optional: true)
                .AddUserSecrets<LoopbackIntegrationTests>(optional: true)
                .AddEnvironmentVariables()
                .Build();

            IConfigurationSection test = config.GetSection("IntegrationTest");
            Assert.SkipUnless(test.GetValue<bool>("Enabled") && test.GetValue<bool>("CreateObjects"),
                "Creates and deletes objects in a live eDirectory. Set IntegrationTest__Enabled=true and IntegrationTest__CreateObjects=true to run it.");

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;

            string parent = test["TempParentDn"] ?? "o=org";
            string root = $"ou=beryllium-test-{Guid.NewGuid().ToString("N")[..8]},{parent}";
            string item = $"cn=item,{root}";

            BerylliumOptions options = new();
            config.GetSection(BerylliumOptions.SectionName).Bind(options);
            options.PersistPendingEvents = false; // a test run must not leave or replay events in the service's folder

            string? monitorAccount = options.Credentials?.Dn;
            Credentials? writerAccount = options.WriterAccount;
            Assert.True(monitorAccount is not null && writerAccount is { Dn: not null, Password: not null }
                && !DN.Comparer.Equals(writerAccount.Dn, monitorAccount),
                "Needs Beryllium:Credentials:User (the monitor's account) and Beryllium:WriterAccount with another User and a Password.");

            options.Filters = [Filter("users", root), Filter("people", root)];
            output?.WriteLine($"monitor = {monitorAccount}, writer = {options.WriterDn}");

            CapturingHandler usersHandler = new();
            CapturingHandler peopleHandler = new();
            LdapConnectionFactory factory = new(options, NullLogger<LdapConnectionFactory>.Instance);
            EventMonitor monitor = new(options, factory,
                new PerFilterHandlerFactory(new() { ["users"] = usersHandler, ["people"] = peopleHandler }),
                NullLogger<EventMonitor>.Instance);

            using LdapConnection admin = await factory.CreateBoundConnectionAsync(ct);
            using LdapConnection writer = await factory.CreateBoundConnectionAsync(writerAccount, ct);
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? run = null;
            try
            {
                // Set up before the monitor starts, so these changes are not seen.
                await admin.AddAsync(new LdapEntry(root,
                [
                    new LdapAttribute("objectClass", "organizationalUnit"),
                    new LdapAttribute("ou", DN.FirstRdn(root)[3..]),
                ]), ct);
                await admin.AddAsync(new LdapEntry(item,
                [
                    new LdapAttribute("objectClass", "organizationalRole"),
                    new LdapAttribute("cn", "item"),
                ]), ct);

                run = monitor.RunAsync(stop.Token);
                await monitor.Ready.WaitAsync(ReadyTimeout, ct);

                // By the monitor's account: reported to both filters.
                await SetDescriptionAsync(admin, item, "by-monitor", ct);
                foreach (CapturingHandler handler in new[] { usersHandler, peopleHandler })
                {
                    DirectoryChangeEvent seen = await handler.WaitForAsync(e => Sets(e, item, "by-monitor"), EventTimeout, ct);
                    Assert.Equal(monitorAccount, seen.Perpetrator, DN.Comparer);
                }

                // By the writer account: reported to neither. The change after it, by the monitor's account again, is
                // handled after it would have been, so once both filters have that one, the writer's was skipped.
                await SetDescriptionAsync(writer, item, "by-writer", ct);
                await SetDescriptionAsync(admin, item, "after-writer", ct);
                foreach (CapturingHandler handler in new[] { usersHandler, peopleHandler })
                {
                    await handler.WaitForAsync(e => Sets(e, item, "after-writer"), EventTimeout, ct);
                }
                output?.WriteLine($"users received {usersHandler.Received.Count} change(s), people {peopleHandler.Received.Count}");
                foreach (CapturingHandler handler in new[] { usersHandler, peopleHandler })
                {
                    Assert.DoesNotContain(handler.Received, e => Sets(e, item, "by-writer"));
                    Assert.DoesNotContain(handler.Received, e => DN.Comparer.Equals(e.Perpetrator ?? "", writerAccount.Dn!));
                }
            }
            finally
            {
                await stop.CancelAsync();
                if (run is not null)
                {
                    try { await run; } catch (OperationCanceledException) { }
                }

                await LiveDirectory.DeleteTreeAsync(admin, root, output);
            }
        }

        private static MonitoredSearch Filter(string name, string root) => new()
        {
            Name = name,
            BaseDn = root,
            Scope = SearchScope.Subtree,
        };

        private static Task SetDescriptionAsync(LdapConnection connection, string dn, string value, CancellationToken ct) =>
            connection.ModifyAsync(dn, new LdapModification(LdapModification.Replace, new LdapAttribute("description", value)), ct);

        private static bool Sets(DirectoryChangeEvent e, string dn, string value) =>
            e.ChangeType == DirectoryChangeType.Modify && DN.Comparer.Equals(e.Dn, dn)
            && e.AttributeChanges.Any(c => c.Attribute.Equals("description", StringComparison.OrdinalIgnoreCase) && c.AddedValues.Contains(value));

        private sealed class PerFilterHandlerFactory(Dictionary<string, IFilterHandler> handlers) : IFilterHandlerFactory
        {
            public IFilterHandler Create(MonitoredSearch filter) => handlers[filter.Name];
        }
    }
}