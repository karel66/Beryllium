using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Tests.Integration
{
    /// <summary>
    /// <see cref="IIdGenerator"/> against a live eDirectory: two generators with connections of their own, as two services
    /// would have, issue all the IDs of one policy at once. It CREATES a policy, only inside a temporary container
    /// ou=beryllium-test-&lt;id&gt; under IntegrationTest:TempParentDn (default o=org), which it removes again. Needs the
    /// class berylliumIdPolicy (schema/id-policy-schema.ldif) in the tree, and Beryllium:WriterAccount with a password
    /// and the rights to read and write in the container. Runs only when IntegrationTest:Enabled and
    /// IntegrationTest:CreateObjects are true.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class IdGeneratorIntegrationTests
    {
        [Fact]
        public async Task Two_services_issuing_from_one_policy_never_give_the_same_id()
        {
            await using LiveContainer live = LiveContainer.Prepare();

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;
            BerylliumOptions options = live.Options;
            Assert.True(options.CanWriteBack, "Needs Beryllium:WriterAccount with a Password.");
            options.IdPolicies.ContainerDn = live.Root;
            options.Drivers =
            [
                new DriverOptions { Name = "users", Filter = { BaseDn = live.Root }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class, Workers = 4 },
            ];

            await live.CreateAsync(ct);
            LdapConnection admin = live.Admin;
            LdapEntry schema = await admin.ReadAsync("cn=schema", ["objectClasses"], ct);
            Assert.SkipUnless(schema.GetAttributeSet().Values.Any(static a => a.StringValueArray.Any(static v => v.Contains("'berylliumIdPolicy'", StringComparison.OrdinalIgnoreCase)
                    && v.Contains(IdPolicy.MinAttribute, StringComparison.OrdinalIgnoreCase))),
                "The tree does not have the class berylliumIdPolicy with the beryl-idPol attributes. Apply schema/id-policy-schema.ldif to run this test.");

            string policy = $"cn=tid,{live.Root}";
            await admin.AddAsync(new LdapEntry(policy,
            [
                new LdapAttribute("objectClass", "berylliumIdPolicy"),
                new LdapAttribute("cn", "tid"),
                new LdapAttribute(IdPolicy.MinAttribute, "100"),
                new LdapAttribute(IdPolicy.MaxAttribute, "139"),
                new LdapAttribute(IdPolicy.PrefixAttribute, "T"),
                new LdapAttribute(IdPolicy.FillAttribute, "TRUE"),
            ]), ct);

            using LdapConnectionPool onePool = new(options, live.Factory, TimeProvider.System, new TestOutputLogger<LdapConnectionPool>(output));
            using LdapConnectionPool otherPool = new(options, live.Factory, TimeProvider.System, new TestOutputLogger<LdapConnectionPool>(output));
            RecordingLogger<IdGenerator> log = new();
            IdGenerator one = new(onePool, options, log), other = new(otherPool, options, log);

            string[] ids = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => (i % 2 == 0 ? one : other).NextIdAsync("tid", ct), ct)));

            Assert.Equal(Enumerable.Range(100, 40).Select(static n => $"T{n}"), ids.Order(StringComparer.Ordinal));
            LdapEntry used = await admin.ReadAsync(policy, [IdPolicy.LastIdAttribute], ct);
            Assert.Equal("139", Assert.Single(used.GetAttributeSet().Values).StringValue);
            output?.WriteLine($"Updates that lost to another caller: {log.Lines.Count(static l => l.Message.Contains("another caller", StringComparison.Ordinal))}");

            Assert.Contains("tid", (await Assert.ThrowsAsync<TransientHandlerException>(() => one.NextIdAsync("tid", ct))).Message);

            // The answers an update gets that was not first, which the generator goes by.
            LdapModification add = new(LdapModification.Add, new LdapAttribute(IdPolicy.LastIdAttribute, "120"));
            int stale = await RefusalAsync(admin, policy, [new LdapModification(LdapModification.Delete, new LdapAttribute(IdPolicy.LastIdAttribute, "119")), add], ct);
            int second = await RefusalAsync(admin, policy, [add], ct);
            output?.WriteLine($"Deleting a last ID that has changed: {stale}; adding a second one: {second}");
            int[] known = [LdapException.NoSuchAttribute, LdapException.AttributeOrValueExists, LdapException.ConstraintViolation];
            Assert.Contains(stale, known);
            Assert.Contains(second, known);
        }

        private static async Task<int> RefusalAsync(LdapConnection connection, string dn, LdapModification[] update, CancellationToken ct) =>
            (await Assert.ThrowsAsync<LdapException>(() => connection.ModifyAsync(dn, update, ct))).ResultCode;
    }
}