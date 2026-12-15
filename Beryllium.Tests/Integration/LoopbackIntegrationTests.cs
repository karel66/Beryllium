using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Novell.Directory.Ldap;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Beryllium.Tests.Integration;

/// <summary>
/// Live test of loopback prevention. It CREATES objects: a temporary container ou=beryllium-test-&lt;id&gt; under
/// IntegrationTest:TempParentDn (default o=org) holding one organizationalRole. Nothing outside that container is
/// touched, and the container is deleted afterwards.
///
/// Two filters watch the container: "own" has the monitor's account (Beryllium:Credentials:User) as its Account, "other"
/// the first filter Account in Beryllium:Filters that differs from it (e.g. a1). The monitor's account changes the
/// entry's description; the change must reach only "other". Beryllium never binds as a filter Account, so no other
/// password is needed.
///
/// Runs only when both IntegrationTest:Enabled and IntegrationTest:CreateObjects are true.
/// </summary>
[Collection(LiveDirectory.Collection)]
public sealed class LoopbackIntegrationTests
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Changes_made_by_a_filters_own_account_are_not_reported_to_it()
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddUserSecrets<LoopbackIntegrationTests>(optional: true)
            .AddEnvironmentVariables()
            .Build();

        var test = config.GetSection("IntegrationTest");
        Assert.SkipUnless(test.GetValue<bool>("Enabled") && test.GetValue<bool>("CreateObjects"),
            "Creates and deletes objects in a live eDirectory. Set IntegrationTest__Enabled=true and IntegrationTest__CreateObjects=true to run it.");

        var ct = TestContext.Current.CancellationToken;
        var output = TestContext.Current.TestOutputHelper;

        string parent = test["TempParentDn"] ?? "o=org";
        string root = $"ou=beryllium-test-{Guid.NewGuid().ToString("N")[..8]},{parent}";
        string item = $"cn=item,{root}";

        var options = new BerylliumOptions();
        config.GetSection(BerylliumOptions.SectionName).Bind(options);
        options.PersistPendingEvents = false; // a test run must not leave or replay events in the service's folder

        string? monitorAccount = options.Credentials?.Dn;
        string? otherAccount = options.Filters
            .Select(f => f.ServiceAccountDn)
            .FirstOrDefault(dn => dn is not null && monitorAccount is not null && !DN.Comparer.Equals(dn, monitorAccount));
        Assert.True(monitorAccount is not null && otherAccount is not null,
            "Needs Beryllium:Credentials:User (the monitor's account) and a filter in Beryllium:Filters with a different Account.");

        var own = Filter("own", root, monitorAccount);
        var other = Filter("other", root, otherAccount);
        options.Filters = [own, other];
        output?.WriteLine($"own = {own.ServiceAccountDn}, other = {other.ServiceAccountDn}");

        var ownHandler = new CapturingHandler();
        var otherHandler = new CapturingHandler();
        var factory = new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance);
        var monitor = new EventMonitor(options, factory,
            new PerFilterHandlerFactory(new() { ["own"] = ownHandler, ["other"] = otherHandler }),
            NullLogger<EventMonitor>.Instance);

        using var admin = await factory.CreateBoundConnectionAsync(ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? run = null;
        try
        {
            // Set up before the monitor starts, so these changes are not seen.
            await admin.AddAsync(new LdapEntry(root, new LdapAttributeSet
            {
                new LdapAttribute("objectClass", "organizationalUnit"),
                new LdapAttribute("ou", DN.FirstRdn(root)[3..]),
            }), ct);
            await admin.AddAsync(new LdapEntry(item, new LdapAttributeSet
            {
                new LdapAttribute("objectClass", "organizationalRole"),
                new LdapAttribute("cn", "item"),
            }), ct);

            run = monitor.RunAsync(stop.Token);
            await monitor.Ready.WaitAsync(ReadyTimeout, ct);

            // Written by the monitor's account: reported to "other" only.
            await SetDescriptionAsync(admin, item, "by-monitor", ct);
            var seen = await otherHandler.WaitForAsync(e => Sets(e, item, "by-monitor"), EventTimeout, ct);
            output?.WriteLine($"other: {CapturingHandler.Describe(seen)} by {seen.Perpetrator}");
            Assert.Equal(monitorAccount, seen.Perpetrator, DN.Comparer);

            // Skipping happens on the reader before dispatch; a short wait covers anything still being handled.
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            output?.WriteLine($"own received {ownHandler.Received.Count} change(s), other {otherHandler.Received.Count}");
            Assert.DoesNotContain(ownHandler.Received, e => DN.Comparer.Equals(e.Perpetrator ?? "", monitorAccount));
            Assert.DoesNotContain(ownHandler.Received, e => Sets(e, item, "by-monitor"));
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

    private static MonitoredSearch Filter(string name, string root, string account) => new()
    {
        Name = name,
        BaseDn = root,
        Scope = SearchScope.Subtree,
        Account = new Credentials { User = account },
    };

    private static Task SetDescriptionAsync(LdapConnection connection, string dn, string value, CancellationToken ct) =>
        connection.ModifyAsync(dn, new LdapModification(LdapModification.Replace, new LdapAttribute("description", value)), ct);

    private static bool Sets(DirectoryChangeEvent e, string dn, string value) =>
        e.ChangeType == DirectoryChangeType.Modify && DN.Comparer.Equals(e.Dn, dn)
        && e.AttributeChanges.Any(c => c.Attribute.Equals("description", StringComparison.OrdinalIgnoreCase) && c.AddedValues.Contains(value));

    private sealed class PerFilterHandlerFactory(Dictionary<string, IDirectoryChangeHandler> handlers) : IFilterHandlerFactory
    {
        public IDirectoryChangeHandler Create(MonitoredSearch filter) => handlers[filter.Name];
    }
}