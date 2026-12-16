using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Http;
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

        private static readonly byte[] Key = Base32.Decode(RequestSignerTests.TestSeed);

        private readonly FakeLdap _directory = new();
        private readonly FakeTimeProvider _clock = new(DateTimeOffset.FromUnixTimeSeconds(1111111109));
        private readonly BerylliumMetrics _metrics = new();
        private LdapConnectionPool? _pool;

        public void Dispose()
        {
            this._pool?.Dispose();
            this._metrics.Dispose();
        }

        private static RestEventPayload Payload(DirectoryChangeType type, params AttributeChange[] changes) =>
            new("users", "cn=a1,o=sys", Guid.NewGuid(), type, "AddValue", Jane, null, changes, "cn=admin,o=sys", "inetOrgPerson",
                DateTimeOffset.UnixEpoch, false);

        private static DirectoryChangeEvent Change(params AttributeChange[] changes) =>
            new("users", DirectoryChangeType.Modify, Jane, null, DateTimeOffset.UnixEpoch, changes)
            {
                EventType = "AddValue",
                EventId = "1.1.1",
                DeliveryId = Guid.NewGuid(),
            };

        private (RestHandler Handler, GroupMembershipResponder Responder) Create(byte[]? requestKey = null)
        {
            MonitoredSearch filter = new()
            {
                Name = "users",
                BaseDn = "ou=users,o=org",
                Url = "https://idm.example/users",
                Account = new Credentials { User = "cn=a1,o=sys", Password = "cms:pw" },
            };
            BerylliumOptions options = new() { Filters = [filter] };
            this._pool = new LdapConnectionPool(options, this._directory.ConnectAsync, new FakeTimeProvider(), NullLogger.Instance, this._metrics);
            GroupMembershipResponder responder = new(Key, this._clock);
            RestHandler handler = new(filter, responder, new RequestSigner(requestKey ?? Key, this._clock), options,
                NullLogger<RestHandler>.Instance, this._metrics, this._pool);
            return (handler, responder);
        }

        [Fact]
        public void A_group_added_to_the_user_gets_the_user_as_a_member()
        {
            string? script = GroupMembershipResponder.Script(Payload(DirectoryChangeType.Modify,
                new AttributeChange("groupMembership", AttributeChangeKind.Added, [Staff], [])));

            Assert.Equal($"version: 1\n\ndn: {Staff}\nchangetype: modify\nadd: member\nmember: {Jane}\n-\n", script);
            Assert.Equal(Staff, Assert.Single(LdifParser.Parse(script!)).Dn);
        }

        [Fact]
        public void A_group_removed_from_the_user_loses_the_member_before_new_groups_get_it()
        {
            string? script = GroupMembershipResponder.Script(Payload(DirectoryChangeType.Modify,
                new AttributeChange("GroupMembership", AttributeChangeKind.Removed, [], [Admins]),
                new AttributeChange("groupMembership", AttributeChangeKind.Added, [Staff], [])));

            IReadOnlyList<LdifRecord> records = LdifParser.Parse(script!);
            Assert.Equal([Admins, Staff], records.Select(static r => r.Dn));
            Assert.Equal([LdifModificationKind.Delete, LdifModificationKind.Add], records.Select(static r => r.Modifications.Single().Kind));
            Assert.All(records, static r => Assert.Equal(Jane, System.Text.Encoding.UTF8.GetString(r.Modifications.Single().Values.Single())));
        }

        private static readonly Dictionary<string, RestEventPayload> NothingToWrite = new()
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
        public void Other_changes_need_no_script(string change)
        {
            Assert.Null(GroupMembershipResponder.Script(NothingToWrite[change]));
        }

        [Fact]
        public void DNs_that_are_not_plain_LDIF_strings_are_base64()
        {
            const string group = "cn=jürgens team,ou=groups,o=org";
            string script = GroupMembershipResponder.Script(Payload(DirectoryChangeType.Modify,
                new AttributeChange("groupMembership", AttributeChangeKind.Added, [group], [])))!;

            Assert.Contains("dn:: ", script);
            Assert.Equal(group, Assert.Single(LdifParser.Parse(script)).Dn);
        }

        [Fact]
        public async Task The_answer_is_applied_to_the_groups_as_the_filter_account()
        {
            this._directory.Add(Staff);
            this._directory.Add(Admins);
            (RestHandler handler, GroupMembershipResponder responder) = this.Create();

            await handler.HandleAsync(Change(
                new AttributeChange("groupMembership", AttributeChangeKind.Removed, [], [Admins]),
                new AttributeChange("groupMembership", AttributeChangeKind.Added, [Staff], [])), TestContext.Current.CancellationToken);

            Assert.Equal([$"modify {Admins} delete:member=1", $"modify {Staff} add:member=1"], this._directory.Applied);
            Assert.Single(responder.Scripts);
            Assert.Equal(0, responder.Refused);
        }

        [Fact]
        public async Task A_change_to_another_attribute_is_answered_without_a_script()
        {
            (RestHandler handler, GroupMembershipResponder responder) = this.Create();

            await handler.HandleAsync(Change(new AttributeChange("title", AttributeChangeKind.Added, ["Engineer"], [])),
                TestContext.Current.CancellationToken);

            Assert.Equal(1, responder.Requests);
            Assert.Empty(responder.Scripts);
            Assert.Empty(this._directory.Applied);
            Assert.Equal(0, this._directory.Connects);
        }

        [Fact]
        public async Task A_request_signed_with_another_seed_is_refused()
        {
            (RestHandler handler, GroupMembershipResponder responder) = this.Create(requestKey: new byte[32]);

            await handler.HandleAsync(Change(new AttributeChange("groupMembership", AttributeChangeKind.Added, [Staff], [])),
                TestContext.Current.CancellationToken);

            Assert.Equal(1, responder.Refused);
            Assert.Empty(responder.Scripts);
            Assert.Empty(this._directory.Applied);
        }
    }
}