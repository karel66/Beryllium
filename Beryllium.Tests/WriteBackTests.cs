using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    public sealed class WriteBackTests : IDisposable
    {
        private const string A1 = "cn=a1,ou=accounts,o=sys";
        private const string Jane = "cn=jane,ou=users,o=org";

        private static readonly DirectoryChangeEvent Change = new(
            "users", DirectoryChangeType.Modify, Jane, null, new DateTimeOffset(2026, 12, 12, 8, 0, 1, TimeSpan.Zero),
            [new AttributeChange("mail", AttributeChangeKind.Added, ["jane@xiam.local"], [])])
        {
            EventType = "AddValue",
            EventId = "1765526400.1.3",
            DeliveryId = Guid.Parse("6f1c2b3a-4d5e-4f60-8a7b-9c0d1e2f3a4b"),
        };

        private const string Script = """
            version: 1

            dn: cn=jane,ou=users,o=org
            changetype: modify
            replace: title
            title: Engineer
            -

            dn: cn=staff,ou=groups,o=org
            changetype: add
            objectClass: groupOfNames
            member: cn=jane,ou=users,o=org

            dn: cn=jane,ou=users,o=org
            changetype: modrdn
            newrdn: cn=jane.doe
            deleteoldrdn: 1
            """;

        private static readonly string[] ScriptApplied =
        [
            "modify cn=jane,ou=users,o=org replace:title=1",
            "add cn=staff,ou=groups,o=org objectClass=1,member=1",
            "rename cn=jane,ou=users,o=org to cn=jane.doe,ou=users,o=org",
        ];

        private readonly FakeLdap _directory = new();
        private readonly BerylliumMetrics _metrics = new();
        private readonly MetricCapture _capture;
        private readonly List<TimeSpan> _waits = [];
        private LdapConnectionPool? _pool;
        private int _calls;

        public WriteBackTests()
        {
            this._capture = new MetricCapture(this._metrics);
            this._directory.Add(Jane);
        }

        public void Dispose()
        {
            this._pool?.Dispose();
            this._capture.Dispose();
            this._metrics.Dispose();
        }

        private PluginFilterHandler Create(string? script, string? password = "cms:pw")
        {
            MonitoredSearch filter = new()
            {
                Name = "users",
                BaseDn = "ou=users,o=org",
                Assembly = TestPlugin.Name,
            };
            BerylliumOptions options = new() { WriterAccount = new Credentials { User = A1, Password = password }, Filters = [filter] };
            this._pool = new LdapConnectionPool(options, this._directory.ConnectAsync, new FakeTimeProvider(), NullLogger.Instance, this._metrics);
            ScriptedHandler plugin = new((_, _) =>
            {
                this._calls++;
                return Task.FromResult(script);
            });
            PluginFilterHandler handler = new(filter, plugin, options, NullLogger<PluginFilterHandler>.Instance, this._metrics, this._pool)
            {
                Delay = (wait, _) => { this._waits.Add(wait); return Task.CompletedTask; },
            };
            handler.Gate.Random = static () => 0.5;
            if (handler.WriteBack is { } writeBack)
            {
                writeBack.Random = static () => 0.5;
            }
            return handler;
        }

        private double Refused(string reason) => this._capture.Sum("beryllium.writeback.refused", ("reason", reason));

        private double Records(string outcome) => this._capture.Sum("beryllium.writeback.records", ("outcome", outcome));

        [Fact]
        public async Task A_returned_script_is_applied_in_order_as_the_writer_account()
        {
            PluginFilterHandler handler = this.Create(Script);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(ScriptApplied, this._directory.Applied);
            Assert.Equal(1, this._calls);
            Assert.Equal(1, this._directory.Connects);
            Assert.Equal(3, this.Records("applied"));
            Assert.Equal(1, this._capture.Sum("beryllium.writeback.records", ("change_type", "modrdn"), ("outcome", "applied")));
            Assert.Empty(this._waits);
        }

        public static TheoryData<string> NothingToApply => ["", "\r\n\r\n", "version: 1\n", "# nothing to do\n\nversion: 1\n"];

        [Theory]
        [MemberData(nameof(NothingToApply))]
        public async Task A_script_without_records_needs_no_connection(string body)
        {
            PluginFilterHandler handler = this.Create(body);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Empty(this._directory.Applied);
            Assert.Equal(0, this._directory.Connects);
            Assert.Empty(this._capture.Recorded("beryllium.writeback.refused"));
        }

        [Fact]
        public async Task Records_without_a_writer_account_password_are_not_applied()
        {
            PluginFilterHandler handler = this.Create(Script, password: null);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Null(handler.WriteBack);
            Assert.Empty(this._directory.Applied);
            Assert.Equal(1, this.Refused("no-password"));
        }

        [Fact]
        public async Task A_script_with_one_bad_record_has_none_applied()
        {
            PluginFilterHandler handler = this.Create(Script + "\n\ndn: cn=x,o=org\nchangetype: modify\nincrement: uidNumber\nuidNumber: 1\n-\n");

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Empty(this._directory.Applied);
            Assert.Equal(0, this._directory.Connects);
            Assert.Equal(1, this.Refused("invalid-ldif"));
        }

        [Fact]
        public async Task A_record_whose_answer_was_lost_counts_as_done_when_found_applied()
        {
            bool lost = false;
            this._directory.Script = op => op.StartsWith("add ", StringComparison.Ordinal) && !lost
                ? (lost = true, (FakeLdap.Error(LdapException.ServerDown), true)).Item2
                : (null, false);
            PluginFilterHandler handler = this.Create(Script);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(ScriptApplied, this._directory.Applied); // the add once, then "already exists" on the new connection
            Assert.Equal(2, this._directory.Connects);
            Assert.Equal(3, this.Records("applied"));
            Assert.Empty(this._waits);
        }

        [Fact]
        public async Task A_rename_whose_answer_was_lost_counts_as_done_when_the_entry_moved()
        {
            bool lost = false;
            this._directory.Script = op => op.StartsWith("rename ", StringComparison.Ordinal) && !lost
                ? (lost = true, (FakeLdap.Error(LdapException.ServerDown), true)).Item2
                : (null, false);
            PluginFilterHandler handler = this.Create(Script);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(ScriptApplied, this._directory.Applied);
            Assert.True(this._directory.Has("cn=jane.doe,ou=users,o=org"));
            Assert.Equal(3, this.Records("applied"));
        }

        [Fact]
        public async Task While_the_server_is_down_it_waits_and_goes_on_from_the_first_record_not_applied()
        {
            int failures = 0;
            this._directory.Script = op => op.StartsWith("add ", StringComparison.Ordinal) && ++failures <= 5
                ? (FakeLdap.Error(LdapException.ServerDown), false)
                : (null, false);
            PluginFilterHandler handler = this.Create(Script);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(ScriptApplied, this._directory.Applied); // the modify is not made again
            Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], this._waits); // 2 tries per attempt
            Assert.Equal(1, this._calls);
        }

        [Fact]
        public async Task A_busy_server_is_waited_for()
        {
            int failures = 0;
            this._directory.Script = op => op.StartsWith("modify ", StringComparison.Ordinal) && ++failures <= 2
                ? (FakeLdap.Error(LdapException.Busy), false)
                : (null, false);
            PluginFilterHandler handler = this.Create(Script);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(ScriptApplied, this._directory.Applied);
            Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], this._waits);
            Assert.Equal(1, this._directory.Connects); // busy is about the server, not the connection
        }

        [Fact]
        public async Task A_failed_connect_is_waited_for()
        {
            this._directory.ConnectError = FakeLdap.Error(LdapException.ConnectError);
            PluginFilterHandler handler = this.Create(Script);
            handler.Delay = (wait, _) =>
            {
                this._waits.Add(wait);
                this._directory.ConnectError = null;
                return Task.CompletedTask;
            };

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(ScriptApplied, this._directory.Applied);
            Assert.Single(this._waits);
        }

        [Fact]
        public async Task A_record_eDirectory_refuses_is_counted_as_failed_and_the_rest_are_still_applied()
        {
            this._directory.Script = static op => op.StartsWith("add ", StringComparison.Ordinal)
                ? (FakeLdap.Error(LdapException.InsufficientAccessRights), false)
                : (null, false);
            PluginFilterHandler handler = this.Create(Script);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal([ScriptApplied[0], ScriptApplied[2]], this._directory.Applied);
            Assert.Equal(2, this.Records("applied"));
            Assert.Equal(1, this._capture.Sum("beryllium.writeback.records", ("change_type", "add"), ("outcome", "failed")));
            Assert.Equal(1, this._capture.Sum("beryllium.writeback.records", ("change_type", "modrdn"), ("outcome", "applied")));
            Assert.Equal(1, this._directory.Connects); // the connection is kept
            Assert.Empty(this._waits);
            Assert.Equal(1, this._calls);
        }

        [Fact]
        public async Task A_refused_bind_is_not_tried_again_and_the_records_count_as_failed()
        {
            this._directory.ConnectError = FakeLdap.Error(LdapException.InvalidCredentials);
            PluginFilterHandler handler = this.Create(Script);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);
            await handler.HandleAsync(Change, TestContext.Current.CancellationToken); // within the bind pause

            Assert.Empty(this._directory.Applied);
            Assert.Equal(1, this._directory.Connects); // one bind for both events
            Assert.Empty(this._waits);
            Assert.Equal(6, this.Records("failed"));
            Assert.Equal(2, this._calls);
        }

        [Fact]
        public async Task An_unexpected_error_while_writing_back_does_not_hand_the_event_over_again()
        {
            // Not a stop: write-back runs after the call, so this cannot be taken for a failed call.
            this._directory.Script = static op => op.StartsWith("add ", StringComparison.Ordinal)
                ? (new OperationCanceledException("library"), false)
                : (null, false);
            PluginFilterHandler handler = this.Create(Script);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(1, this._calls);
            Assert.Equal([ScriptApplied[0]], this._directory.Applied);
            Assert.Empty(this._waits);
        }

        [Fact]
        public async Task A_stop_during_the_wait_leaves_the_event_pending()
        {
            this._directory.ConnectError = FakeLdap.Error(LdapException.ConnectError);
            PluginFilterHandler handler = this.Create(Script);
            using CancellationTokenSource stop = new();
            handler.Delay = async (_, ct) =>
            {
                await stop.CancelAsync();
                ct.ThrowIfCancellationRequested();
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.HandleAsync(Change, stop.Token));

            Assert.Empty(this._directory.Applied);
        }
    }
}