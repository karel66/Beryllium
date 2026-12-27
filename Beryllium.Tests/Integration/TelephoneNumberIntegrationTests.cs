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
    /// End-to-end tests against a live eDirectory: they change an attribute on a test entry and check that the
    /// monitor reports it live. They WRITE to the directory, so they are skipped unless IntegrationTest:Enabled
    /// is true, for example:
    ///   $env:IntegrationTest__Enabled = "true"; dotnet test
    /// Connection settings come from the service's appsettings.json, then user secrets, then environment variables.
    /// Optional: IntegrationTest:EntryDn, IntegrationTest:Attribute, IntegrationTest:Value, IntegrationTest:OtherValue.
    /// The attribute must be empty on the entry before each test; each test leaves it empty again.
    /// The tests in this class run one after another (same xUnit collection), so they never touch the entry at once.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class TelephoneNumberIntegrationTests
    {
        private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(15);

        [Fact]
        public Task Setting_and_clearing_an_attribute_is_reported_live() => RunLiveAsync(async live =>
        {
            // Set: an LDAP replace on an empty attribute sends DeleteAttribute + AddValue.
            await live.ReplaceAsync(live.Value);
            DirectoryChangeEvent added = await live.Handler.WaitForAsync(e => IsChange(e, live, "AddValue", live.Value), EventTimeout, live.Ct);

            Assert.Equal(DirectoryChangeType.Modify, added.ChangeType);
            Assert.Equal(AttributeChangeKind.Added, Assert.Single(added.AttributeChanges).Kind);
            Assert.Equal(live.Options.Credentials?.Dn, added.Perpetrator, ignoreCase: true);
            Assert.NotNull(added.EventTime);
            Assert.InRange(added.EventTime!.Value, DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddMinutes(1));

            // Taken here, so that the wait for the clear's DeleteAttribute below does not return this one.
            await live.Handler.WaitForAsync(e => IsChange(e, live, "DeleteAttribute", null), EventTimeout, live.Ct);

            await Task.Delay(TimeSpan.FromSeconds(1.5), live.Ct);

            // Clear: DeleteValue (with the value) + DeleteAttribute (no value).
            await live.ClearAsync();
            DirectoryChangeEvent removed = await live.Handler.WaitForAsync(e => IsChange(e, live, "DeleteValue", live.Value), EventTimeout, live.Ct);
            Assert.Equal(AttributeChangeKind.Removed, Assert.Single(removed.AttributeChanges).Kind);
            // eDirectory dates a DeleteValue with the time the value was added.
            Assert.Equal(added.EventTime, removed.EventTime);

            DirectoryChangeEvent cleared = await live.Handler.WaitForAsync(e => IsChange(e, live, "DeleteAttribute", null), EventTimeout, live.Ct);
            AttributeChange all = Assert.Single(cleared.AttributeChanges);
            Assert.Equal(AttributeChangeKind.Removed, all.Kind);
            Assert.Empty(all.RemovedValues);
            Assert.True(cleared.EventTime > added.EventTime);
        });

        [Fact]
        public Task Replacing_an_existing_value_is_reported_as_separate_events() => RunLiveAsync(async live =>
        {
            await live.ReplaceAsync(live.Value);
            await live.Handler.WaitForAsync(e => IsChange(e, live, "AddValue", live.Value), EventTimeout, live.Ct);
            await live.Handler.WaitForAsync(e => IsChange(e, live, "DeleteAttribute", null), EventTimeout, live.Ct); // the first replace's, or it could be counted below
            await Task.Delay(TimeSpan.FromSeconds(1.5), live.Ct);
            int before = live.Handler.Received.Count;

            // LDAP replace over an existing value: DeleteValue(old), DeleteAttribute, AddValue(new), in that order.
            await live.ReplaceAsync(live.OtherValue);
            await live.Handler.WaitForAsync(e => IsChange(e, live, "AddValue", live.OtherValue), EventTimeout, live.Ct);

            List<DirectoryChangeEvent> replace = [.. live.Handler.Received.Skip(before).Where(e => DN.Comparer.Equals(e.Dn, live.EntryDn) && e.AttributeChanges.Any(a => IsAttribute(a, live)))];
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;
            foreach (DirectoryChangeEvent e in replace)
            {
                output?.WriteLine(CapturingHandler.Describe(e) + $" ts={e.EventId}");
            }

            Assert.Equal(["DeleteValue", "DeleteAttribute", "AddValue"], replace.Select(e => e.EventType));
            Assert.Equal([live.Value], replace[0].AttributeChanges[0].RemovedValues);
            Assert.Empty(replace[1].AttributeChanges[0].RemovedValues);
            Assert.Equal([live.OtherValue], replace[2].AttributeChanges[0].AddedValues);
        });

        // ------------------------------------------------------------------ harness

        private static bool IsAttribute(AttributeChange a, LiveContext live) =>
            string.Equals(a.Attribute, live.Attribute, StringComparison.OrdinalIgnoreCase);

        private static bool IsChange(DirectoryChangeEvent e, LiveContext live, string eventType, string? value) =>
            e.EventType == eventType
            && DN.Comparer.Equals(e.Dn, live.EntryDn)
            && e.AttributeChanges.Any(a => IsAttribute(a, live)
                                           && (value is null || a.AddedValues.Contains(value) || a.RemovedValues.Contains(value)));

        /// <summary>Checks preconditions, runs the monitor around <paramref name="body"/> and always clears the attribute again.</summary>
        private static async Task RunLiveAsync(Func<LiveContext, Task> body)
        {
            IConfigurationRoot config = LiveDirectory.Configuration();
            IConfigurationSection test = config.GetSection(LiveDirectory.Section);
            Assert.SkipUnless(test.GetValue<bool>("Enabled"),
                "Writes to a live eDirectory. Set IntegrationTest__Enabled=true to run it.");

            string entryDn = test["EntryDn"] ?? "cn=hruser,ou=Users,o=org";
            string attribute = test["Attribute"] ?? "telephoneNumber";
            string value = test["Value"] ?? "+372 0000 0000";
            string otherValue = test["OtherValue"] ?? "+372 0000 0001";
            CancellationToken ct = TestContext.Current.CancellationToken;

            BerylliumOptions options = LiveDirectory.ServiceOptions(config);

            DriverOptions? driver = options.Drivers.FirstOrDefault(f => DN.IsInScope(entryDn, f.Filter.BaseDn, f.Filter.Scope)
                && (f.Filter.Attributes.Count == 0 || f.Filter.Attributes.Contains(attribute, StringComparer.OrdinalIgnoreCase)));
            Assert.True(driver is not null, $"No entry in Beryllium:Drivers covers {entryDn} and monitors {attribute}.");
            options.Drivers = [driver]; // a second one that covers the entry would report each change twice

            LdapConnectionFactory factory = new(options, NullLogger<LdapConnectionFactory>.Instance);
            CapturingHandler handler = new();
            EventMonitor monitor = new(options, factory,
                new DelegateHandlerFactory(handler),
                NullLogger<EventMonitor>.Instance);

            using LdapConnection admin = await factory.CreateBoundConnectionAsync(ct);
            LdapEntry before = await admin.ReadAsync(entryDn, [attribute], ct);
            Assert.False(before.Contains(attribute),
                $"{attribute} on {entryDn} already has a value; the test only runs on an empty attribute so it cannot overwrite data.");

            LiveContext live = new(admin, handler, options, entryDn, attribute, value, otherValue, ct);
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task run = monitor.RunAsync(stop.Token);
            try
            {
                await monitor.Ready.WaitAsync(ReadyTimeout, ct);
                await body(live);
            }
            finally
            {
                try
                {
                    if (live.Modified)
                    {
                        await LdapConnectionFactory.Limited(token => admin.ModifyAsync(entryDn,
                            new LdapModification(LdapModification.Delete, new LdapAttribute(attribute)), token),
                            admin, LiveDirectory.CleanupTimeout, "clean-up", CancellationToken.None);
                    }
                }
                catch (LdapException ex) when (ex.ResultCode == LdapException.NoSuchAttribute)
                {
                    // already gone
                }
                catch (Exception ex) when (LiveDirectory.IsDirectoryError(ex))
                {
                    // Reported, not thrown: it would hide why the test itself failed.
                    TestContext.Current.TestOutputHelper?.WriteLine($"Cleanup: could not clear {attribute} on {entryDn}, which may still have a test value: {ex.Message}");
                }
                finally
                {
                    // Also when the clean-up failed: the monitor must not go on in the background.
                    await stop.CancelAsync();
                    try { await run; } catch (OperationCanceledException) { }
                }
            }
        }

        private sealed class LiveContext(
            LdapConnection admin, CapturingHandler handler, BerylliumOptions options,
            string entryDn, string attribute, string value, string otherValue, CancellationToken ct)
        {
            public CapturingHandler Handler { get; } = handler;
            public BerylliumOptions Options { get; } = options;
            public string EntryDn { get; } = entryDn;
            public string Attribute { get; } = attribute;
            public string Value { get; } = value;
            public string OtherValue { get; } = otherValue;
            public CancellationToken Ct { get; } = ct;

            /// <summary>True while the attribute may hold a test value, so the harness clears it afterwards.</summary>
            public bool Modified { get; private set; }

            public async Task ReplaceAsync(string newValue)
            {
                this.Modified = true;
                await admin.ModifyAsync(this.EntryDn, new LdapModification(LdapModification.Replace, new LdapAttribute(this.Attribute, newValue)), this.Ct);
            }

            public async Task ClearAsync()
            {
                await admin.ModifyAsync(this.EntryDn, new LdapModification(LdapModification.Delete, new LdapAttribute(this.Attribute)), this.Ct);
                this.Modified = false;
            }
        }
    }
}