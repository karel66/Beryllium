using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Logging;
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

        private static readonly HandlerResponse Response = new(
            new ModifyEntry(Jane, [AttributeModification.Replace("title", "Engineer")]),
            new AddEntry("cn=staff,ou=groups,o=org", [new EntryAttribute("objectClass", "groupOfNames"), new EntryAttribute("member", Jane)]),
            new RenameEntry(Jane, "cn=jane.doe", true));

        private static readonly string[] ScriptApplied =
        [
            "modify cn=jane,ou=users,o=org replace:title[1]",
            "add cn=staff,ou=groups,o=org objectClass[1],member[1]",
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

        private PluginFilterHandler Create(HandlerResponse? response, string? password = "cms:pw", ILogger<PluginFilterHandler>? logger = null) =>
            this.Create(() => Task.FromResult(response), password, logger);

        private PluginFilterHandler Create(Func<Task<HandlerResponse?>> step, string? password = "cms:pw", ILogger<PluginFilterHandler>? logger = null)
        {
            DriverOptions driver = new()
            {
                Name = "users",
                Filter = { BaseDn = "ou=users,o=org" },
                HandlerAssembly = TestPlugin.Assembly,
                HandlerClass = TestPlugin.Class,
            };
            BerylliumOptions options = new() { WriterAccount = new Credentials { User = A1, Password = password }, Drivers = [driver] };
            this._pool = new LdapConnectionPool(options, this._directory.ConnectAsync, new FakeTimeProvider(), NullLogger.Instance, this._metrics);
            ScriptedHandler plugin = new((_, _) =>
            {
                this._calls++;
                return step();
            });
            PluginFilterHandler handler = new(driver, plugin, options, logger ?? NullLogger<PluginFilterHandler>.Instance, this._metrics, this._pool)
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
        public async Task A_returned_response_is_applied_in_order_as_the_writer_account()
        {
            PluginFilterHandler handler = this.Create(Response);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(ScriptApplied, this._directory.Applied);
            Assert.Equal(1, this._calls);
            Assert.Equal(1, this._directory.Connects);
            Assert.Equal(3, this.Records("applied"));
            Assert.Equal(1, this._capture.Sum("beryllium.writeback.records", ("change_type", "modrdn"), ("outcome", "applied")));
            Assert.Empty(this._waits);
        }

        [Fact]
        public async Task With_every_record_done_before_a_restart_nothing_is_left_to_write()
        {
            WriteBack writeBack = this.Create(Response).WriteBack!;
            this._directory.ConnectError = FakeLdap.Error(LdapException.ServerDown);

            await writeBack.ApplyAsync(new DriverOptions { Name = "users" }, Change, Response.Records, static (_, _) => throw new InvalidOperationException("waits"),
                TestContext.Current.CancellationToken, start: Response.Records.Count);

            Assert.Equal(0, this._directory.Connects);
        }

        [Theory]
        [InlineData("null")]
        [InlineData("None")]
        [InlineData("a new response")]
        public async Task A_response_without_records_needs_no_connection(string kind)
        {
            HandlerResponse? response = kind switch
            {
                "None" => HandlerResponse.None,
                "a new response" => new HandlerResponse(),
                _ => null,
            };
            PluginFilterHandler handler = this.Create(response);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Empty(this._directory.Applied);
            Assert.Equal(0, this._directory.Connects);
            Assert.Empty(this._capture.Recorded("beryllium.writeback.refused"));
        }

        [Fact]
        public async Task Records_without_a_writer_account_password_are_not_applied()
        {
            PluginFilterHandler handler = this.Create(Response, password: null);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Null(handler.WriteBack);
            Assert.Empty(this._directory.Applied);
            Assert.Equal(1, this.Refused("no-password"));
        }

        [Fact]
        public async Task A_handler_building_a_bad_record_writes_nothing()
        {
            PluginFilterHandler handler = this.Create(() =>
            {
                _ = new ModifyEntry(Jane, []);
                return Task.FromResult<HandlerResponse?>(Response);
            });

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Empty(this._directory.Applied);
            Assert.Equal(0, this._directory.Connects);
            Assert.Equal("failed", Assert.Single(this._capture.Recorded("beryllium.handler.duration")).Tags["outcome"]);
            Assert.Equal(0, this.Refused("no-password"));
            Assert.Empty(this._capture.Recorded("beryllium.writeback.refused"));
            Assert.Equal(1, this._calls);
        }

        [Fact]
        public async Task Write_back_logs_name_records_without_values()
        {
            this._directory.Script = static op => op.StartsWith("add ", StringComparison.Ordinal)
                ? (FakeLdap.Error(LdapException.InsufficientAccessRights), false)
                : (null, false);
            RecordingLogger<PluginFilterHandler> logger = new();
            PluginFilterHandler handler = this.Create(Response, logger: logger);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            List<string> lines = [.. logger.Lines.Select(static l => l.Message + l.Exception)];
            Assert.Contains(lines, static l => l.Contains("record 2 (cn=staff,ou=groups,o=org, add)", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, static l => l.Contains("Engineer", StringComparison.Ordinal) || l.Contains("jane.doe", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, static l => l.Contains("groupOfNames", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("cn=jane,ou=users,o=org", null, "cn=jane.doe,ou=users,o=org")]
        [InlineData("cn=jane,ou=users,o=org", "ou=staff,o=org", "cn=jane.doe,ou=staff,o=org")]
        [InlineData("o=org", null, "cn=jane.doe")]
        public void The_new_dn_of_a_rename_follows_the_parent(string dn, string? newSuperior, string expected)
        {
            Assert.Equal(expected, RecordWriter.NewDn(new RenameEntry(dn, "cn=jane.doe", true, newSuperior)));
        }

        [Fact]
        public async Task A_record_whose_answer_was_lost_counts_as_done_when_found_applied()
        {
            this._directory.FailOnce("add ", LdapException.ServerDown, afterApply: true);
            PluginFilterHandler handler = this.Create(Response);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(ScriptApplied, this._directory.Applied); // the add once, then "already exists" on the new connection
            Assert.Equal(2, this._directory.Connects);
            Assert.Equal(3, this.Records("applied"));
            Assert.Empty(this._waits);
        }

        [Fact]
        public async Task A_modify_tried_again_that_conflicts_counts_as_done_only_when_all_of_it_holds()
        {
            this._directory.SetValues(Jane, "member", "a");
            // The first try never reaches the server; tried again, adding "a" fails, so eDirectory adds neither value.
            this._directory.FailOnce("modify ", LdapException.ServerDown, afterApply: false);
            PluginFilterHandler handler = this.Create(new HandlerResponse(new ModifyEntry(Jane, [AttributeModification.Add("member", "a", "b")])));

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(["a"], this._directory.ValuesOf(Jane, "member"));
            Assert.Equal(1, this.Records("failed"));
            Assert.Equal(0, this.Records("applied"));
        }

        [Fact]
        public async Task A_modify_whose_answer_was_lost_counts_as_done_when_all_of_it_holds()
        {
            this._directory.SetValues(Jane, "member", "a");
            this._directory.SetValues(Jane, "title", "Engineer");
            this._directory.FailOnce("modify ", LdapException.ServerDown, afterApply: true);
            PluginFilterHandler handler = this.Create(new HandlerResponse(new ModifyEntry(Jane,
                [AttributeModification.Add("member", "b"), AttributeModification.Delete("title", "Engineer"), AttributeModification.Replace("mail", "j@x")])));

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(["a", "b"], this._directory.ValuesOf(Jane, "member"));
            Assert.Equal(1, this.Records("applied"));
            Assert.Equal(0, this.Records("failed"));
        }

        [Fact]
        public async Task Modifications_of_one_attribute_are_checked_as_they_build_on_each_other()
        {
            this._directory.SetValues(Jane, "member", "x");
            this._directory.SetValues(Jane, "title", "Engineer");
            // Applied, but the answer is lost; tried again, deleting "Engineer" fails because it is gone.
            this._directory.FailOnce("modify ", LdapException.ServerDown, afterApply: true);
            PluginFilterHandler handler = this.Create(new HandlerResponse(new ModifyEntry(Jane,
            [
                AttributeModification.Replace("member", "a"),
                AttributeModification.Add("member", "b"),
                AttributeModification.Delete("member", "a"),
                AttributeModification.Add("member", "c"),
                AttributeModification.Delete("title", "Engineer"),
            ])));

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(["b", "c"], this._directory.ValuesOf(Jane, "member"));
            Assert.Equal(1, this.Records("applied"));
            Assert.Equal(0, this.Records("failed"));
        }

        [Fact]
        public async Task A_modify_whose_end_state_does_not_hold_counts_as_failed()
        {
            this._directory.SetValues(Jane, "member", "x");
            this._directory.SetValues(Jane, "title", "Engineer");
            // The first try never reaches the server, and something else removed the title meanwhile.
            this._directory.FailOnce("modify ", LdapException.ServerDown, afterApply: false);
            PluginFilterHandler handler = this.Create(new HandlerResponse(new ModifyEntry(Jane,
                [AttributeModification.Delete("member"), AttributeModification.Add("member", "b"), AttributeModification.Delete("title", "Engineer")])));
            this._directory.SetValues(Jane, "title");

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(["x"], this._directory.ValuesOf(Jane, "member"));
            Assert.Equal(1, this.Records("failed"));
        }

        [Fact]
        public async Task A_replayed_event_counts_records_applied_before_the_stop_as_done()
        {
            this._directory.Add("cn=staff,ou=groups,o=org"); // added before the service stopped
            this._directory.Add("cn=jane.doe,ou=users,o=org"); // and the rename made
            this._directory.Entries.Remove(DN.Normalize(Jane));
            PluginFilterHandler handler = this.Create(new HandlerResponse(
                new AddEntry("cn=staff,ou=groups,o=org", [new EntryAttribute("objectClass", "groupOfNames")]),
                new RenameEntry(Jane, "cn=jane.doe", true),
                new DeleteEntry("cn=gone,o=org")));

            await handler.HandleAsync(Change with { Replayed = true }, TestContext.Current.CancellationToken);

            Assert.Equal(3, this.Records("applied"));
            Assert.Equal(0, this.Records("failed"));
        }

        [Fact]
        public async Task A_rename_whose_answer_was_lost_counts_as_done_when_the_entry_moved()
        {
            this._directory.FailOnce("rename ", LdapException.ServerDown, afterApply: true);
            PluginFilterHandler handler = this.Create(Response);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(ScriptApplied, this._directory.Applied);
            Assert.True(this._directory.Has("cn=jane.doe,ou=users,o=org"));
            Assert.Equal(3, this.Records("applied"));
        }

        [Theory]
        [InlineData(LdapException.Busy)]
        [InlineData(LdapException.Unavailable)]
        public async Task A_busy_server_does_not_settle_whether_a_record_was_applied(int resultCode)
        {
            // The rename is applied but its answer is lost; the read that is to find the entry moved is refused once.
            this._directory.SetValues(Jane, "mail", "jane@xiam.local");
            int renames = 0, reads = 0;
            this._directory.Script = op =>
            {
                if (op.StartsWith("rename ", StringComparison.Ordinal) && ++renames == 1)
                {
                    return (FakeLdap.Error(LdapException.ServerDown), true);
                }
                return (op.StartsWith("read ", StringComparison.Ordinal) && ++reads == 1 ? FakeLdap.Error(resultCode) : null, false);
            };
            PluginFilterHandler handler = this.Create(Response);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(ScriptApplied, this._directory.Applied);
            Assert.Equal([TimeSpan.FromSeconds(1)], this._waits);
            Assert.Equal(3, this.Records("applied"));
            Assert.Equal(0, this.Records("failed"));
            Assert.Equal(["jane@xiam.local"], this._directory.ValuesOf("cn=jane.doe,ou=users,o=org", "mail"));
        }

        [Fact]
        public async Task While_the_server_is_down_it_waits_and_goes_on_from_the_first_record_not_applied()
        {
            int failures = 0;
            this._directory.Script = op => op.StartsWith("add ", StringComparison.Ordinal) && ++failures <= 5
                ? (FakeLdap.Error(LdapException.ServerDown), false)
                : (null, false);
            PluginFilterHandler handler = this.Create(Response);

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
            PluginFilterHandler handler = this.Create(Response);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(ScriptApplied, this._directory.Applied);
            Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], this._waits);
            Assert.Equal(1, this._directory.Connects); // busy is about the server, not the connection
        }

        [Fact]
        public async Task A_failed_connect_is_waited_for()
        {
            this._directory.ConnectError = FakeLdap.Error(LdapException.ConnectError);
            PluginFilterHandler handler = this.Create(Response);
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
            PluginFilterHandler handler = this.Create(Response);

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
            PluginFilterHandler handler = this.Create(Response);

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
            PluginFilterHandler handler = this.Create(Response);

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(1, this._calls);
            Assert.Equal([ScriptApplied[0]], this._directory.Applied);
            Assert.Empty(this._waits);
        }

        [Fact]
        public async Task An_attribute_named_twice_in_an_add_keeps_the_values_of_both()
        {
            // LDAP names are case-insensitive, and an add request may carry each attribute only once.
            PluginFilterHandler handler = this.Create(new HandlerResponse(new AddEntry("cn=staff,ou=groups,o=org", [
                new EntryAttribute("objectClass", "top"),
                new EntryAttribute("cn", "staff"),
                new EntryAttribute("objectClass", "groupOfNames"),
                new EntryAttribute("OBJECTCLASS", "extensibleObject"),
                new EntryAttribute("member", Jane)])));

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(["add cn=staff,ou=groups,o=org objectClass[3],cn[1],member[1]"], this._directory.Applied);
        }

        [Fact]
        public async Task A_stop_during_the_wait_leaves_the_event_pending()
        {
            this._directory.ConnectError = FakeLdap.Error(LdapException.ConnectError);
            PluginFilterHandler handler = this.Create(Response);
            using CancellationTokenSource stop = new();
            handler.Delay = async (_, ct) =>
            {
                await stop.CancelAsync();
                ct.ThrowIfCancellationRequested();
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.HandleAsync(Change, stop.Token));

            Assert.Empty(this._directory.Applied);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_modify_that_names_the_attribute_by_OID_is_checked_by_its_values(bool applied)
        {
            this._directory.Aliases["2.5.4.42"] = "givenName"; // a read returns the schema name
            this._directory.SetValues(Jane, "givenName", "Jan");
            this._directory.SetValues(Jane, "title", "Engineer");
            this._directory.FailOnce("modify ", LdapException.ServerDown, afterApply: applied);
            PluginFilterHandler handler = this.Create(new HandlerResponse(new ModifyEntry(Jane,
                [AttributeModification.Delete("2.5.4.42"), AttributeModification.Delete("title", "Engineer")])));
            if (!applied)
            {
                this._directory.SetValues(Jane, "title"); // something else removed it, so the second try fails
            }

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(applied ? [] : ["Jan"], this._directory.ValuesOf(Jane, "givenName"));
            Assert.Equal(applied ? 1 : 0, this.Records("applied"));
            Assert.Equal(applied ? 0 : 1, this.Records("failed"));
        }

        [Fact]
        public async Task A_replace_by_OID_whose_answer_was_lost_counts_as_done()
        {
            this._directory.Aliases["2.5.4.42"] = "givenName";
            this._directory.SetValues(Jane, "givenName", "Jan");
            this._directory.SetValues(Jane, "title", "Engineer");
            this._directory.FailOnce("modify ", LdapException.ServerDown, afterApply: true);
            PluginFilterHandler handler = this.Create(new HandlerResponse(new ModifyEntry(Jane,
                [AttributeModification.Replace("2.5.4.42", "Jane"), AttributeModification.Delete("title", "Engineer")])));

            await handler.HandleAsync(Change, TestContext.Current.CancellationToken);

            Assert.Equal(1, this.Records("applied"));
        }
    }
}