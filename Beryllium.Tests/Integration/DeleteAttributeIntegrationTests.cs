using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;

using Novell.Directory.Ldap;

namespace Beryllium.Tests.Integration
{
    /// <summary>
    /// <see cref="SourceEntry.DeleteAttribute"/> against a live eDirectory. It is written as a replace without values, and relies on
    /// the server accepting that for an attribute the entry does not have, as RFC 4511 says. It CREATES an object, only
    /// inside a temporary container ou=beryllium-test-&lt;id&gt; under IntegrationTest:TempParentDn (default o=org), which it
    /// removes again. The account written as is IntegrationTest:WriteBackAccount (User, Password) when set, otherwise the
    /// monitor's Beryllium:Credentials. Runs only when IntegrationTest:Enabled and IntegrationTest:CreateObjects are true.
    /// </summary>
    [Collection(LiveDirectory.Collection)]
    public sealed class DeleteAttributeIntegrationTests
    {
        private const string Missing = "telephoneNumber";

        [Fact]
        public async Task An_attribute_the_entry_does_not_have_can_be_deleted_alone_and_with_other_changes()
        {
            await using LiveContainer live = LiveContainer.Prepare();

            CancellationToken ct = TestContext.Current.CancellationToken;
            ITestOutputHelper? output = TestContext.Current.TestOutputHelper;
            string item = $"cn=item,{live.Root}";
            BerylliumOptions options = live.Options;
            DriverOptions driver = new() { Name = "delete-attribute-test", Filter = { BaseDn = live.Root }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class };
            options.WriterAccount = live.Settings.GetSection("WriteBackAccount").Get<Credentials>() is { Dn: not null } configured
                ? configured
                : options.Credentials ?? throw new InvalidOperationException("Needs Beryllium:Credentials or IntegrationTest:WriteBackAccount.");
            options.Drivers = [driver];

            using BerylliumMetrics metrics = new();
            using MetricCapture capture = new(metrics);
            using LdapConnectionPool pool = new(options, live.Factory, TimeProvider.System, new TestOutputLogger<LdapConnectionPool>(output), metrics);

            await live.CreateAsync(ct);
            LdapConnection admin = live.Admin;
            await admin.AddAsync(new LdapEntry(item,
            [
                new LdapAttribute("objectClass", "organizationalRole"),
                new LdapAttribute("cn", "item"),
                new LdapAttribute("description", "first"),
            ]), ct);
            Assert.Equal((null, "first"), await ReadAsync());

            // Alone: nothing to remove, and nothing else changes.
            await HandleAsync(static source => source.DeleteAttribute(Missing));
            Assert.Equal((null, "first"), await ReadAsync());

            // In one modify with another change, which a refusal would leave out too.
            await HandleAsync(static source => source.SetAttribute("description", "second").DeleteAttribute(Missing));
            Assert.Equal((null, "second"), await ReadAsync());

            // One that is there goes, with all its values.
            await HandleAsync(static source => source.SetAttribute(Missing, "+372 555 0100", "+372 555 0101"));
            Assert.NotNull((await ReadAsync()).Missing);
            await HandleAsync(static source => source.DeleteAttribute(Missing));
            Assert.Equal((null, "second"), await ReadAsync());

            Assert.Equal(4, capture.Sum("beryllium.writeback.records", ("outcome", "applied")));
            Assert.Equal(0, capture.Sum("beryllium.writeback.records", ("outcome", "failed")));
            Assert.Empty(capture.Recorded("beryllium.writeback.refused"));

            // Why it is not written as a delete. Only noted: DeleteAttribute does not depend on it.
            Exception? refusal = await Record.ExceptionAsync(() =>
                admin.ModifyAsync(item, [new LdapModification(LdapModification.Delete, new LdapAttribute(Missing))], ct));
            output?.WriteLine($"A delete of the missing attribute: {(refusal is LdapException ldap ? $"refused with {ldap.ResultCode}" : refusal?.GetType().Name ?? "accepted")}");

            async Task HandleAsync(Action<SourceChanges> script)
            {
                PluginFilterHandler handler = new(driver, ScriptedBaseHandler.Runs(script), options, new TestOutputLogger<PluginFilterHandler>(output), metrics, pool);
                await handler.HandleAsync(new DirectoryChangeEvent(driver.Name, DirectoryChangeType.Modify, item, null, DateTimeOffset.UtcNow, []) { DeliveryId = Guid.NewGuid() }, ct);
            }

            async Task<(string? Missing, string? Description)> ReadAsync()
            {
                LdapAttributeSet attributes = (await admin.ReadAsync(item, [Missing, "description"], ct)).GetAttributeSet();
                return (attributes.TryGetValue(Missing, out LdapAttribute? missing) ? missing.StringValue : null,
                    attributes.TryGetValue("description", out LdapAttribute? description) ? description.StringValue : null);
            }
        }
    }
}