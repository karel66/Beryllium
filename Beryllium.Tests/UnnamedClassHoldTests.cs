using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests
{
    public sealed class UnnamedClassHoldTests : IDisposable
    {
        private const string Jane = "cn=jane,ou=users,o=x";

        private readonly WatchedTimeProvider _time = new();
        private readonly RecordingLogger<UnnamedClassHoldTests> _logger = new();
        private readonly CancellationTokenSource _stop = new();

        public void Dispose() => this._stop.Dispose();

        private UnnamedClassHold Hold(int maxEvents = 10_000) => new(this._logger, this._time) { MaxEvents = maxEvents };

        /// <summary>A filter whose worker is not started, so what it was given stays counted in Pending.</summary>
        private FilterPipeline Pipeline(string name, DelegateHandler? handler = null)
        {
            DriverOptions driver = new() { Name = name, Filter = { BaseDn = "o=x", ObjectClass = ["inetOrgPerson"] } };
            return new FilterPipeline(driver, new PausableHandler(name, handler ?? new DelegateHandler(), NullLogger.Instance), NullLogger.Instance, this._stop);
        }

        private static EdirEvent Event(EdirEventType type, string dn, string objectClass = "", string? newDn = null) =>
            new((int)type, 1, EdirEventDataType.EntryEventData, Entry: dn, ClassId: objectClass, NewDn: newDn);

        private static PendingEvent Created(string dn) =>
            PendingEvent.From(Event(EdirEventType.CreateEntry, dn), new ClassifiedEvent(DirectoryChangeType.Add, dn, null, null), DateTimeOffset.UnixEpoch);

        [Fact]
        public void The_wait_is_never_shorter_than_a_timer_can_wait()
        {
            UnnamedClassHold hold = this.Hold();
            FilterPipeline users = this.Pipeline("users");
            Assert.Null(hold.Wait);
            hold.Add(users, Created(Jane));
            Assert.Equal(UnnamedClassHold.HoldFor, hold.Wait);

            // Task.Delay ends at once for less than a millisecond, so the monitor would spin on it.
            this._time.Advance(UnnamedClassHold.HoldFor - TimeSpan.FromTicks(5));
            Assert.Equal(TimeSpan.FromMilliseconds(1), hold.Wait);
            hold.ReleaseExpired();
            Assert.Equal(0, users.Pending);

            this._time.Advance(TimeSpan.FromTicks(5));
            Assert.Equal(TimeSpan.Zero, hold.Wait);
            hold.ReleaseExpired();
            Assert.Equal(1, users.Pending);
            Assert.Null(hold.Wait);
        }

        [Fact]
        public void A_change_of_the_system_clock_does_not_end_the_wait()
        {
            UnnamedClassHold hold = this.Hold();
            FilterPipeline users = this.Pipeline("users");
            hold.Add(users, Created(Jane));

            this._time.ClockChange = TimeSpan.FromHours(1);
            hold.ReleaseExpired();

            Assert.Equal(0, users.Pending);
            Assert.Equal(UnnamedClassHold.HoldFor, hold.Wait);
        }

        [Fact]
        public void Each_event_held_for_an_entry_renews_its_time_but_not_that_of_another()
        {
            UnnamedClassHold hold = this.Hold();
            FilterPipeline users = this.Pipeline("users");
            hold.Add(users, Created(Jane));
            hold.Add(users, Created("cn=john,ou=users,o=x"));
            this._time.Advance(TimeSpan.FromSeconds(3));
            hold.Add(users, Created(Jane));

            this._time.Advance(TimeSpan.FromSeconds(2));
            hold.ReleaseExpired();

            Assert.Equal(1, users.Pending); // john's
            Assert.Equal(TimeSpan.FromSeconds(3), hold.Wait);
        }

        [Fact]
        public void A_move_that_names_no_class_takes_what_is_held_to_the_new_DN()
        {
            const string moved = "cn=jane,ou=b,o=x";
            UnnamedClassHold hold = this.Hold();
            FilterPipeline users = this.Pipeline("users");
            hold.Add(users, Created(Jane));

            hold.Observe(Event(EdirEventType.MoveSourceEntry, Jane, "Unknown", moved));
            hold.Observe(Event(EdirEventType.AddValue, Jane, "inetOrgPerson"));
            Assert.Equal(0, users.Pending);
            hold.Observe(Event(EdirEventType.AddValue, moved, "inetOrgPerson"));

            Assert.Equal(1, users.Pending);
            Assert.Empty(this._logger.Lines);
        }

        [Fact]
        public async Task What_is_held_under_both_DNs_of_a_move_is_delivered_in_the_order_it_arrived()
        {
            const string moved = "cn=jane,ou=b,o=x";
            List<string> handled = [];
            UnnamedClassHold hold = this.Hold();
            FilterPipeline users = this.Pipeline("users", new DelegateHandler((change, _) =>
            {
                handled.Add(change.Dn);
                return Task.CompletedTask;
            }));
            hold.Add(users, Created(Jane));
            hold.Add(users, Created(moved));
            hold.Add(users, Created(Jane));
            hold.Add(users, Created(moved));

            hold.Observe(Event(EdirEventType.MoveSourceEntry, Jane, newDn: moved));
            Assert.Equal(0, users.Pending);
            hold.Observe(Event(EdirEventType.AddValue, moved, "inetOrgPerson"));
            Assert.Null(hold.Wait);

            users.Start();
            users.Complete();
            await users.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal([Jane, moved, Jane, moved], handled);
        }

        [Theory]
        [InlineData(EdirEventType.MoveSourceEntry, true)]
        [InlineData(EdirEventType.MoveSourceEntry, false)]
        [InlineData(EdirEventType.RenameEntry, true)]
        public void A_move_or_rename_that_names_the_class_releases_what_is_held_under_both_DNs(EdirEventType type, bool heldAtOld)
        {
            const string renamed = "cn=janet,ou=users,o=x";
            UnnamedClassHold hold = this.Hold();
            FilterPipeline users = this.Pipeline("users");
            if (heldAtOld)
            {
                hold.Add(users, Created(Jane));
            }
            hold.Add(users, Created(renamed));

            hold.Observe(Event(type, Jane, "inetOrgPerson", renamed));

            Assert.Equal(heldAtOld ? 2 : 1, users.Pending);
            Assert.Null(hold.Wait);
        }

        [Fact]
        public void When_the_oldest_entry_is_released_the_others_keep_their_own_time()
        {
            UnnamedClassHold hold = this.Hold();
            FilterPipeline users = this.Pipeline("users");
            hold.Add(users, Created(Jane));
            this._time.Advance(TimeSpan.FromSeconds(2));
            hold.Add(users, Created("cn=john,ou=users,o=x"));
            hold.Observe(Event(EdirEventType.AddValue, Jane, "inetOrgPerson"));

            this._time.Advance(TimeSpan.FromSeconds(3));
            Assert.Equal(TimeSpan.Zero, hold.Wait); // still jane's
            hold.ReleaseExpired();

            Assert.Equal(1, users.Pending); // john is held on
            Assert.Equal(TimeSpan.FromSeconds(2), hold.Wait);
        }

        [Theory]
        [InlineData("", true)]
        [InlineData(null, false)] // a ChangePassword: no class will follow
        [InlineData("Unknown", false)]
        [InlineData("inetOrgPerson", false)]
        public void Only_an_empty_class_is_waited_for(string? objectClass, bool expected)
        {
            EdirEvent e = new((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Entry: Jane, ClassId: objectClass);

            Assert.Equal(expected, UnnamedClassHold.IsUnnamed(e));
        }

        [Fact]
        public void Each_filter_is_told_how_many_of_its_events_went_out_unmatched()
        {
            UnnamedClassHold hold = this.Hold();
            FilterPipeline users = this.Pipeline("users");
            FilterPipeline staff = this.Pipeline("staff");
            hold.Add(users, Created(Jane));
            hold.Add(staff, Created(Jane));
            hold.Add(users, Created(Jane));

            hold.ReleaseAll();

            Assert.Equal((2, 1), (users.Pending, staff.Pending));
            Assert.Equal([("users", true), ("staff", false)],
                this._logger.Lines.Select(static l => ((string)l.Filter!, l.ToString().Contains("its 2 held event(s)", StringComparison.Ordinal))));
        }

        [Fact]
        public void With_too_many_events_held_the_oldest_entries_go_out_early()
        {
            UnnamedClassHold hold = this.Hold(maxEvents: 10);
            FilterPipeline users = this.Pipeline("users");
            for (int i = 0; i < 11; i++)
            {
                hold.Add(users, Created($"cn=u{i},ou=users,o=x"));
                this._time.Advance(TimeSpan.FromMilliseconds(100));
            }

            Assert.Equal(6, users.Pending); // half of the most is kept
            Assert.Contains("cn=u5,", this._logger.Lines[^1].ToString());
            Assert.Equal(TimeSpan.FromMilliseconds(4500), hold.Wait); // u6's
        }
    }
}