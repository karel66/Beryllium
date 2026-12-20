using System.Text;

using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    public sealed class EventClassifierTests
    {
        private static readonly HashSet<string> Passwords = new(["userPassword", "privateKey", "publicKey"], StringComparer.OrdinalIgnoreCase);

        private static EdirEvent Entry(EdirEventType type, string entry, string? newDn = null) =>
            new((int)type, 1, EdirEventDataType.EntryEventData, Entry: entry, NewDn: newDn);

        private static EdirEvent Value(EdirEventType type, string attribute, string? value) =>
            new((int)type, 1, EdirEventDataType.ValueEventData, Entry: "cn=a,o=x", Attribute: attribute,
                Value: value is null ? [] : Encoding.UTF8.GetBytes(value));

        [Fact]
        public void Create_and_delete_map_to_add_and_delete()
        {
            Assert.Equal(new ClassifiedEvent(DirectoryChangeType.Add, "cn=a,o=x", null, null),
                EventClassifier.Classify(Entry(EdirEventType.CreateEntry, "cn=a,o=x"), Passwords));
            Assert.Equal(new ClassifiedEvent(DirectoryChangeType.Delete, "cn=a,o=x", null, null),
                EventClassifier.Classify(Entry(EdirEventType.DeleteEntry, "cn=a,o=x"), Passwords));
        }

        [Theory]
        [InlineData("cn=b,ou=u,o=x")] // full DN, as eDirectory 9 sends it
        [InlineData("cn=b")]          // RDN only
        public void Rename_reports_old_and_new_DN(string newName)
        {
            ClassifiedEvent c = EventClassifier.Classify(Entry(EdirEventType.RenameEntry, "cn=a,ou=u,o=x", newName), Passwords)!;
            Assert.Equal(DirectoryChangeType.ModDn, c.ChangeType);
            Assert.Equal("cn=a,ou=u,o=x", c.PreviousDn);
            Assert.Equal("cn=b,ou=u,o=x", c.Dn);
        }

        [Fact]
        public void Move_is_reported_from_MoveSourceEntry_and_MoveDestEntry_is_skipped()
        {
            // eDirectory 9: MoveDestEntry (new DN, no newDN) first, then MoveSourceEntry (old DN, newDN = new DN).
            Assert.Null(EventClassifier.Classify(Entry(EdirEventType.MoveDestEntry, "cn=a,ou=new,o=x"), Passwords));

            ClassifiedEvent c = EventClassifier.Classify(Entry(EdirEventType.MoveSourceEntry, "cn=a,ou=old,o=x", "cn=a,ou=new,o=x"), Passwords)!;
            Assert.Equal(DirectoryChangeType.ModDn, c.ChangeType);
            Assert.Equal("cn=a,ou=old,o=x", c.PreviousDn);
            Assert.Equal("cn=a,ou=new,o=x", c.Dn);

            Assert.Null(EventClassifier.Classify(Entry(EdirEventType.MoveSourceEntry, "cn=a,ou=old,o=x"), Passwords));
        }

        [Fact]
        public void Value_events_carry_the_single_value()
        {
            ClassifiedEvent add = EventClassifier.Classify(Value(EdirEventType.AddValue, "telephoneNumber", "+1"), Passwords)!;
            Assert.Equal(DirectoryChangeType.Modify, add.ChangeType);
            Assert.Equal("telephoneNumber", add.Attribute!.Attribute);
            Assert.Equal(AttributeChangeKind.Added, add.Attribute.Kind);
            Assert.Equal(["+1"], add.Attribute.AddedValues);
            Assert.Empty(add.Attribute.RemovedValues);

            ClassifiedEvent delete = EventClassifier.Classify(Value(EdirEventType.DeleteValue, "telephoneNumber", "+1"), Passwords)!;
            Assert.Equal(AttributeChangeKind.Removed, delete.Attribute!.Kind);
            Assert.Equal(["+1"], delete.Attribute.RemovedValues);

            ClassifiedEvent all = EventClassifier.Classify(Value(EdirEventType.DeleteAttribute, "telephoneNumber", null), Passwords)!;
            Assert.Equal(AttributeChangeKind.Removed, all.Attribute!.Kind);
            Assert.Empty(all.Attribute.RemovedValues);
            Assert.Empty(all.Attribute.AddedValues);
        }

        [Fact]
        public void Binary_values_are_base64()
        {
            EdirEvent e = new((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData,
                Entry: "cn=a,o=x", Attribute: "GUID", Value: [0x00, 0xFF, 0x10]);
            Assert.Equal("base64:AP8Q", EventClassifier.Classify(e, Passwords)!.Attribute!.AddedValues[0]);

            // Even when all bytes of an Octet String (e.g. GUID) happen to be printable ASCII, binary syntax stays base64.
            EdirEvent printableGuid = new((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData,
                Entry: "cn=a,o=x", Attribute: "GUID", Syntax: "1.3.6.1.4.1.1466.115.121.1.40",
                Value: Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOP"));
            Assert.Equal("base64:" + Convert.ToBase64String(Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOP")),
                EventClassifier.Classify(printableGuid, Passwords)!.Attribute!.AddedValues[0]);

            // A single NUL byte stays base64, while a NUL-terminated string value is decoded as text.
            Assert.Equal("base64:AA==", ValueFormatter.Format([0x00]));
            Assert.Equal("jdoe@example.org", ValueFormatter.Format(Encoding.UTF8.GetBytes("jdoe@example.org\0")));
        }

        [Theory]
        [InlineData("userPassword")]
        [InlineData("PRIVATEKEY")]
        [InlineData("publicKey")]
        public void Value_events_on_password_attributes_are_never_reported(string attribute)
        {
            Assert.Null(EventClassifier.Classify(Value(EdirEventType.AddValue, attribute, "secret"), Passwords));
            Assert.Null(EventClassifier.Classify(Value(EdirEventType.DeleteValue, attribute, "secret"), Passwords));
        }

        [Fact]
        public void ChangePassword_is_a_password_change_without_values()
        {
            ClassifiedEvent c = EventClassifier.Classify(new EdirEvent((int)EdirEventType.ChangePassword, 0, EdirEventDataType.GeneralEventData, Entry: "cn=a,o=x"), Passwords)!;
            Assert.Equal(DirectoryChangeType.PasswordChange, c.ChangeType);
            Assert.Null(c.Attribute);
        }

        [Fact]
        public void Events_without_an_entry_and_unknown_types()
        {
            Assert.Null(EventClassifier.Classify(new EdirEvent((int)EdirEventType.AddValue, 1, EdirEventDataType.None), Passwords));
            Assert.Equal(DirectoryChangeType.Other,
                EventClassifier.Classify(new EdirEvent((int)EdirEventType.Login, 1, EdirEventDataType.GeneralEventData, Entry: "cn=a,o=x"), Passwords)!.ChangeType);
        }
    }

    public sealed class EntryLevelErrorTests
    {
        [Theory]
        [InlineData(LdapException.InsufficientAccessRights)]
        [InlineData(LdapException.Referral)]
        [InlineData(LdapException.UnwillingToPerform)]
        public void Per_entry_errors_fall_back_to_scope(int code) =>
            Assert.Contains(code, FilterChecker.EntryLevelErrors);

        [Theory]
        [InlineData(LdapException.ServerDown)]
        [InlineData(LdapException.ConnectError)]
        [InlineData(LdapException.LdapTimeout)]
        [InlineData(LdapException.Busy)]
        [InlineData(LdapException.Unavailable)]
        public void Connection_errors_still_end_the_session(int code) =>
            Assert.DoesNotContain(code, FilterChecker.EntryLevelErrors);
    }

    public sealed class FilterWorkerTests
    {
        private static readonly MonitoredSearch AllUsers = new() { Name = "users", BaseDn = "ou=users,o=x" };

        private static ClassifiedEvent Change(DirectoryChangeType type) =>
            new(type, "cn=a,ou=users,o=x", null,
                type == DirectoryChangeType.Modify ? new AttributeChange("mail", AttributeChangeKind.Removed, [], ["a@x"]) : null);

        [Theory]
        [InlineData(DirectoryChangeType.Modify, false)]
        [InlineData(DirectoryChangeType.Other, false)]
        [InlineData(DirectoryChangeType.Add, true)]
        [InlineData(DirectoryChangeType.ModDn, true)]
        [InlineData(DirectoryChangeType.PasswordChange, true)]
        public void Value_events_on_a_gone_entry_are_skipped(DirectoryChangeType type, bool reported) =>
            Assert.Equal(reported, FilterChecker.ShouldReport(Change(type), FilterCheck.Gone));

        [Fact]
        public void Filter_results_decide_the_rest()
        {
            Assert.True(FilterChecker.ShouldReport(Change(DirectoryChangeType.Modify), FilterCheck.Match));
            Assert.True(FilterChecker.ShouldReport(Change(DirectoryChangeType.Modify), FilterCheck.Unreadable));
            Assert.False(FilterChecker.ShouldReport(Change(DirectoryChangeType.Add), FilterCheck.NoMatch));
        }

        [Fact]
        public void A_worker_that_never_started_joins_at_once()
        {
            using CancellationTokenSource session = new();
            using FilterWorker worker = new(AllUsers, new ThrowingHandler(), NullLogger.Instance, session);
            worker.Complete();
            Assert.True(worker.Completion.Within(TimeSpan.Zero));
            Assert.False(worker.IsAlive);
        }

        [Fact]
        public void A_handler_timeout_is_logged_and_the_worker_carries_on()
        {
            using CancellationTokenSource session = new();
            ThrowingHandler handler = new();
            using FilterWorker worker = new(AllUsers, handler, NullLogger.Instance, session);
            EdirEvent e = new((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Entry: "cn=a,ou=users,o=x");
            worker.Start();
            worker.Post(e, Change(DirectoryChangeType.Add)); // handler throws TaskCanceledException
            worker.Post(e, Change(DirectoryChangeType.Add));
            worker.Complete();

            Assert.True(worker.Completion.Within(TimeSpan.FromSeconds(10)));
            Assert.Null(worker.Fault);
            Assert.False(session.IsCancellationRequested);
            Assert.Equal(2, handler.Calls);
        }

        [Fact]
        public async Task A_worker_that_fails_goes_on_with_its_next_event_after_a_pause()
        {
            using CancellationTokenSource stop = new();
            Microsoft.Extensions.Time.Testing.FakeTimeProvider time = new();
            BrokenHandler handler = new();
            using FilterWorker worker = new(AllUsers, handler, NullLogger.Instance, stop, time: time);
            worker.Start();
            worker.Post(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=bad,ou=users,o=x"), new ClassifiedEvent(DirectoryChangeType.Add, "cn=bad,ou=users,o=x", null, null));
            worker.Post(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: "cn=good,ou=users,o=x"), new ClassifiedEvent(DirectoryChangeType.Add, "cn=good,ou=users,o=x", null, null));

            Assert.True(SpinWait.SpinUntil(() => worker.Fault is not null, TimeSpan.FromSeconds(5)));
            Assert.Equal(["cn=bad,ou=users,o=x"], handler.Calls); // pausing, not spinning
            time.Advance(FilterWorker.MaxFaultPause);
            Assert.True(SpinWait.SpinUntil(() => handler.Calls.Count == 2, TimeSpan.FromSeconds(5)));

            Assert.Equal(["cn=bad,ou=users,o=x", "cn=good,ou=users,o=x"], handler.Calls);
            Assert.True(worker.IsAlive);
            Assert.False(stop.IsCancellationRequested);
            await stop.CancelAsync();
            Assert.True(worker.Completion.Within(TimeSpan.FromSeconds(5)));
        }

        /// <summary>Fails on cn=bad in a way the worker itself trips over: its error log line cannot name the handler.</summary>
        private sealed class BrokenHandler : Beryllium.Handlers.IFilterHandler
        {
            public List<string> Calls { get; } = [];

            public string Name => this.Calls.Count > 0 && this.Calls[^1].StartsWith("cn=bad", StringComparison.Ordinal)
                ? throw new InvalidOperationException("broken")
                : nameof(BrokenHandler);

            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
            {
                lock (this.Calls)
                {
                    this.Calls.Add(change.Dn);
                }
                return change.Dn.StartsWith("cn=bad", StringComparison.Ordinal) ? throw new IOException("down") : Task.CompletedTask;
            }
        }

        private sealed class ThrowingHandler : Beryllium.Handlers.IFilterHandler
        {
            public int Calls;

            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) =>
                ++this.Calls == 1 ? throw new TaskCanceledException("HTTP request timed out") : Task.CompletedTask;
        }
    }

    public sealed class ChangeTimeTests
    {
        [Theory]
        [InlineData(EdirEventType.AddValue, true)]
        [InlineData(EdirEventType.DeleteAttribute, true)]
        [InlineData(EdirEventType.CreateEntry, true)]
        [InlineData(EdirEventType.DeleteValue, false)]
        [InlineData(EdirEventType.RenameEntry, false)]
        [InlineData(EdirEventType.MoveSourceEntry, false)]
        public void Old_timestamps_are_not_taken_as_the_change_time(EdirEventType type, bool isChangeTime) =>
            Assert.Equal(isChangeTime, EventClassifier.TimestampIsChangeTime((int)type));
    }
}