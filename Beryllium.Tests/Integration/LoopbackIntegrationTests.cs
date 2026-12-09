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
/// Live test of loopback prevention with the service accounts of the configured filters (the first two in
/// EDirectory:Filters that have a ServiceAccountDn and ServiceAccountPassword, e.g. a1 and a2). It CREATES objects:
/// a temporary container ou=beryllium-test-&lt;id&gt; under IntegrationTest:TempParentDn (default o=Xiam), whose ACL
/// lets the two accounts write attributes inside it, holding one organizationalRole. Nothing outside that container
/// is touched, and the container is deleted afterwards.
///
/// Two filters watch the container, "a" with the first account and "b" with the second. Each account changes the
/// entry's description over a connection from CreateServiceAccountConnectionAsync. The change must reach only the
/// filter of the other account.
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
            .AddUserSecrets<LoopbackIntegrationTests>(optional: true)
            .AddEnvironmentVariables()
            .Build();

        var test = config.GetSection("IntegrationTest");
        Assert.SkipUnless(test.GetValue<bool>("Enabled") && test.GetValue<bool>("CreateObjects"),
            "Creates and deletes objects in a live eDirectory. Set IntegrationTest__Enabled=true and IntegrationTest__CreateObjects=true to run it.");

        var ct = TestContext.Current.CancellationToken;
        var output = TestContext.Current.TestOutputHelper;

        string parent = test["TempParentDn"] ?? "o=Xiam";
        string root = $"ou=beryllium-test-{Guid.NewGuid().ToString("N")[..8]},{parent}";
        string item = $"cn=item,{root}";

        var options = new EDirectoryOptions();
        config.GetSection(EDirectoryOptions.SectionName).Bind(options);
        options.PersistPendingEvents = false; // a test run must not leave or replay events in the service's folder

        var accounts = options.Filters
            .Where(f => f.HasServiceAccount && !string.IsNullOrEmpty(f.ServiceAccountPassword))
            .DistinctBy(f => f.ServiceAccountDn!, DN.Comparer)
            .Take(2)
            .ToList();
        Assert.True(accounts.Count == 2,
            "Needs two filters in EDirectory:Filters with different ServiceAccountDn values and their ServiceAccountPassword " +
            "(EDirectory:Filters:<index>:ServiceAccountPassword in user secrets or the environment).");

        var a = Filter("a", root, accounts[0]);
        var b = Filter("b", root, accounts[1]);
        options.Filters = [a, b];
        output?.WriteLine($"a = {a.ServiceAccountDn}, b = {b.ServiceAccountDn}");

        var handlerA = new CapturingHandler();
        var handlerB = new CapturingHandler();
        var factory = new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance);
        var monitor = new EventMonitor(options, factory,
            new PerFilterHandlerFactory(new() { ["a"] = handlerA, ["b"] = handlerB }),
            NullLogger<EventMonitor>.Instance);

        using var admin = await factory.CreateBoundConnectionAsync(ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? run = null;
        try
        {
            // Set up as the admin before the monitor starts, so these changes are not seen.
            await admin.AddAsync(new LdapEntry(root, new LdapAttributeSet
            {
                new LdapAttribute("objectClass", "organizationalUnit"),
                new LdapAttribute("ou", DN.FirstRdn(root)[3..]),
                // Compare, read and write on all attributes of everything in the container, for both accounts.
                new LdapAttribute("ACL", [
                    $"7#subtree#{a.ServiceAccountDn}#[All Attributes Rights]",
                    $"7#subtree#{b.ServiceAccountDn}#[All Attributes Rights]",
                ]),
            }), ct);
            await admin.AddAsync(new LdapEntry(item, new LdapAttributeSet
            {
                new LdapAttribute("objectClass", "organizationalRole"),
                new LdapAttribute("cn", "item"),
            }), ct);

            using var asA = await factory.CreateServiceAccountConnectionAsync(a, ct);
            using var asB = await factory.CreateServiceAccountConnectionAsync(b, ct);

            run = monitor.RunAsync(stop.Token);
            await monitor.Ready.WaitAsync(ReadyTimeout, ct);

            // Written by a: reported to b only.
            await SetDescriptionAsync(asA, item, "by-a", ct);
            var seenByB = await handlerB.WaitForAsync(e => Sets(e, item, "by-a"), EventTimeout, ct);
            output?.WriteLine($"b: {CapturingHandler.Describe(seenByB)} by {seenByB.Perpetrator}");
            Assert.Equal(a.ServiceAccountDn, seenByB.Perpetrator, DN.Comparer);

            // Written by b: reported to a only.
            await SetDescriptionAsync(asB, item, "by-b", ct);
            var seenByA = await handlerA.WaitForAsync(e => Sets(e, item, "by-b"), EventTimeout, ct);
            output?.WriteLine($"a: {CapturingHandler.Describe(seenByA)} by {seenByA.Perpetrator}");
            Assert.Equal(b.ServiceAccountDn, seenByA.Perpetrator, DN.Comparer);

            // Skipping happens on the reader before dispatch; a short wait covers anything still being handled.
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            output?.WriteLine($"a received {handlerA.Received.Count} change(s), b {handlerB.Received.Count}");
            Assert.DoesNotContain(handlerA.Received, e => DN.Comparer.Equals(e.Perpetrator ?? "", a.ServiceAccountDn!));
            Assert.DoesNotContain(handlerB.Received, e => DN.Comparer.Equals(e.Perpetrator ?? "", b.ServiceAccountDn!));
            Assert.DoesNotContain(handlerA.Received, e => Sets(e, item, "by-a"));
            Assert.DoesNotContain(handlerB.Received, e => Sets(e, item, "by-b"));
        }
        finally
        {
            await stop.CancelAsync();
            if (run is not null)
                try { await run; } catch (OperationCanceledException) { }

            await LiveDirectory.DeleteTreeAsync(admin, root, output);
        }
    }

    private static MonitoredSearch Filter(string name, string root, MonitoredSearch account) => new()
    {
        Name = name,
        BaseDn = root,
        Scope = SearchScope.Subtree,
        ServiceAccountDn = account.ServiceAccountDn,
        ServiceAccountPassword = account.ServiceAccountPassword,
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
