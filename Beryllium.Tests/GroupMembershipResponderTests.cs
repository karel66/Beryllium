using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Beryllium.Tests
{
    public sealed class GroupMembershipResponderTests : IDisposable
    {
        private const string Jane = "cn=jane,ou=users,o=org";
        private const string Staff = "cn=staff,ou=groups,o=org";
        private const string Admins = "cn=admins,ou=groups,o=org";

        private readonly FakeLdap _directory = new();
        private readonly BerylliumMetrics _metrics = new();
        private LdapConnectionPool? _pool;

        public void Dispose()
        {
            this._pool?.Dispose();
            this._metrics.Dispose();
        }

        private static DirectoryChangeEvent Payload(DirectoryChangeType type, params AttributeChange[] changes) =>
            new("users", type, Jane, null, DateTimeOffset.UnixEpoch, changes)
            {
                EventType = "AddValue",
                EventId = "1.1.1",
                DeliveryId = Guid.NewGuid(),
            };

        private static DirectoryChangeEvent Change(params AttributeChange[] changes) =>
            new("users", DirectoryChangeType.Modify, Jane, null, DateTimeOffset.UnixEpoch, changes)
            {
                EventType = "AddValue",
                EventId = "1.1.1",
                DeliveryId = Guid.NewGuid(),
            };

        private (PluginDriverHandler Handler, GroupMembershipResponder Responder) Create()
        {
            DriverOptions driver = new()
            {
                Name = "users",
                Filter = { BaseDn = "ou=users,o=org" },
                HandlerAssembly = TestPlugin.Assembly,
                HandlerClass = TestPlugin.Class,
            };
            BerylliumOptions options = new() { WriterAccount = new Credentials { User = "cn=a1,o=sys", Password = "cms:pw" }, Drivers = [driver] };
            this._pool = new LdapConnectionPool(options, this._directory.ConnectAsync, new FakeTimeProvider(), NullLogger.Instance, this._metrics);
            GroupMembershipResponder responder = new();
            PluginDriverHandler handler = new(driver, responder, options, NullLogger<PluginDriverHandler>.Instance, this._metrics, this._pool);
            return (handler, responder);
        }

        private static void AssertMember(ChangeRecord record, string group, ModificationKind kind)
        {
            ModifyEntry modify = Assert.IsType<ModifyEntry>(record);
            Assert.Equal(group, modify.Dn);
            AttributeModification modification = Assert.Single(modify.Modifications);
            Assert.Equal(kind, modification.Kind);
            Assert.Equal("member", modification.Attribute);
            Assert.Equal(Jane, System.Text.Encoding.UTF8.GetString(Assert.Single(modification.Values)));
        }

        [Fact]
        public void A_group_added_to_the_user_gets_the_user_as_a_member()
        {
            HandlerResponse? response = GroupMembershipResponder.Response(Payload(DirectoryChangeType.Modify,
                new AttributeChange("groupMembership", AttributeChangeKind.Added, [Staff], [])));

            AssertMember(Assert.Single(response!.Records), Staff, ModificationKind.Add);
        }

        [Fact]
        public void A_group_removed_from_the_user_loses_the_member_before_new_groups_get_it()
        {
            HandlerResponse? response = GroupMembershipResponder.Response(Payload(DirectoryChangeType.Modify,
                new AttributeChange("GroupMembership", AttributeChangeKind.Removed, [], [Admins]),
                new AttributeChange("groupMembership", AttributeChangeKind.Added, [Staff], [])));

            Assert.Equal(2, response!.Records.Count);
            AssertMember(response.Records[0], Admins, ModificationKind.Delete);
            AssertMember(response.Records[1], Staff, ModificationKind.Add);
        }

        private static readonly Dictionary<string, DirectoryChangeEvent> NothingToWrite = new()
        {
            ["another attribute"] = Payload(DirectoryChangeType.Modify, new AttributeChange("title", AttributeChangeKind.Added, ["Engineer"], [])),
            ["DeleteAttribute"] = Payload(DirectoryChangeType.Modify, new AttributeChange("groupMembership", AttributeChangeKind.Removed, [], [])),
            ["a deleted user"] = Payload(DirectoryChangeType.Delete, new AttributeChange("groupMembership", AttributeChangeKind.Removed, [], [Staff])),
            ["a rename"] = Payload(DirectoryChangeType.ModDn),
        };

        [Theory]
        [InlineData("another attribute")]
        [InlineData("DeleteAttribute")]
        [InlineData("a deleted user")]
        [InlineData("a rename")]
        public void Other_changes_need_no_response(string change)
        {
            Assert.Null(GroupMembershipResponder.Response(NothingToWrite[change]));
        }

        [Fact]
        public void DNs_with_non_ASCII_characters_are_kept()
        {
            const string group = "cn=jürgens team,ou=groups,o=org";
            HandlerResponse? response = GroupMembershipResponder.Response(Payload(DirectoryChangeType.Modify,
                new AttributeChange("groupMembership", AttributeChangeKind.Added, [group], [])));

            AssertMember(Assert.Single(response!.Records), group, ModificationKind.Add);
        }

        [Fact]
        public async Task The_response_is_applied_to_the_groups_as_the_writer_account()
        {
            this._directory.Add(Staff);
            this._directory.Add(Admins);
            (PluginDriverHandler handler, GroupMembershipResponder responder) = this.Create();

            await handler.HandleAsync(Change(
                new AttributeChange("groupMembership", AttributeChangeKind.Removed, [], [Admins]),
                new AttributeChange("groupMembership", AttributeChangeKind.Added, [Staff], [])), TestContext.Current.CancellationToken);

            Assert.Equal([$"modify {Admins} delete:member[1]", $"modify {Staff} add:member[1]"], this._directory.Applied);
            Assert.Single(responder.Responses);
        }

        [Fact]
        public async Task A_change_to_another_attribute_gets_no_response()
        {
            (PluginDriverHandler handler, GroupMembershipResponder responder) = this.Create();

            await handler.HandleAsync(Change(new AttributeChange("title", AttributeChangeKind.Added, ["Engineer"], [])),
                TestContext.Current.CancellationToken);

            Assert.Equal(1, responder.Calls);
            Assert.Empty(responder.Responses);
            Assert.Empty(this._directory.Applied);
            Assert.Equal(0, this._directory.Connects);
        }
    }
}