using System.Collections.Concurrent;

using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Beryllium.Tests
{
    /// <summary>
    /// The two stages: events are checked against the LDAP filter as they arrive, and only those that pass are saved and
    /// delivered, so a slow receiver neither delays the check nor lets later directory changes hide earlier events.
    /// </summary>
    public sealed class CheckStageTests : IDisposable
    {
        private static readonly FilterOptions Users = new() { Name = "users", BaseDn = "ou=users,o=x", LdapFilter = "(title=x)" };

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-checks-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(this._dir))
            {
                Directory.Delete(this._dir, recursive: true);
            }
        }

        private static EdirEvent ValueEvent(string dn, string value) =>
            new((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Perpetrator: "cn=admin,o=x",
                Entry: dn, ClassId: "inetOrgPerson", Timestamp: new EdirTimestamp(1_700_000_000, 1, 7),
                Attribute: "mail", Syntax: "1.3.6.1.4.1.1466.115.121.1.26", Value: System.Text.Encoding.UTF8.GetBytes(value));

        private static PendingEvent Mail(string dn, string value) =>
            PendingEvent.From(ValueEvent(dn, value),
                new ClassifiedEvent(DirectoryChangeType.Modify, dn, null, new AttributeChange("mail", AttributeChangeKind.Added, [value], [])),
                DateTimeOffset.UtcNow);

        /// <summary>A directory the checker reads: DN → matches the filter. Missing = gone.</summary>
        private sealed class FakeDirectory
        {
            public readonly ConcurrentDictionary<string, bool> Entries = new(StringComparer.OrdinalIgnoreCase);

            public Task<FilterCheckResult> Check(FilterPipeline pipeline, ClassifiedEvent change, CancellationToken ct) =>
                Task.FromResult(!this.Entries.TryGetValue(change.Dn, out bool matches) ? FilterCheckResult.Gone
                    : matches ? FilterCheckResult.Match : FilterCheckResult.NoMatch);
        }

        private sealed class Harness : IDisposable
        {
            public readonly CancellationTokenSource Session = new();
            public readonly FilterPipeline Pipeline;
            public readonly FilterChecker Checker;
            public readonly CheckStage Checks;

            public Harness(IFilterHandler handler, FakeDirectory directory, EventSpool? spool)
            {
                this.Pipeline = new FilterPipeline(Users, [new FilterWorker(Users, handler, NullLogger.Instance, this.Session, spool)], spool);
                this.Checker = new FilterChecker(null, null, NullLogger.Instance, this.Session) { CheckOverride = directory.Check };
                this.Checks = new CheckStage([this.Checker]);
            }

            public void Start()
            {
                this.Pipeline.Workers[0].Start();
                this.Checker.Start();
            }

            public void Finish()
            {
                this.Checker.Complete();
                Assert.True(this.Checker.Completion.Within(TimeSpan.FromSeconds(10)));
                this.Pipeline.Workers[0].Complete();
                Assert.True(this.Pipeline.Workers[0].Completion.Within(TimeSpan.FromSeconds(10)));
            }

            public void Dispose()
            {
                this.Checker.Dispose();
                this.Pipeline.Workers[0].Dispose();
                this.Session.Dispose();
            }
        }

        private sealed class GatedHandler : IFilterHandler
        {
            public readonly ManualResetEventSlim Open = new(false);
            public readonly ManualResetEventSlim Entered = new(false);
            public readonly ConcurrentQueue<DirectoryChangeEvent> Handled = new();

            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
            {
                this.Entered.Set();
                this.Open.Wait(ct);
                this.Handled.Enqueue(change);
                return Task.CompletedTask;
            }
        }

        private static PendingEvent Deleted(string dn) =>
            PendingEvent.From(ValueEvent(dn, "-") with { EventType = (int)EdirEventType.DeleteEntry },
                new ClassifiedEvent(DirectoryChangeType.Delete, dn, null, null), DateTimeOffset.UtcNow);

        private static PendingEvent Created(string dn) =>
            PendingEvent.From(ValueEvent(dn, "-") with { EventType = (int)EdirEventType.CreateEntry },
                new ClassifiedEvent(DirectoryChangeType.Add, dn, null, null), DateTimeOffset.UtcNow);

        private static PendingEvent MailRemoved(string dn, string value) =>
            PendingEvent.From(ValueEvent(dn, value) with { EventType = (int)EdirEventType.DeleteValue },
                new ClassifiedEvent(DirectoryChangeType.Modify, dn, null, new AttributeChange("mail", AttributeChangeKind.Removed, [], [value])),
                DateTimeOffset.UtcNow);

        /// <summary>A filter pipeline whose worker is not started, so what passes the check stays queued and can be counted.</summary>
        private static FilterPipeline Unstarted(FilterOptions filter, CancellationTokenSource session) =>
            new(filter, [new FilterWorker(filter, new GatedHandler(), NullLogger.Instance, session, null)], null);

        /// <summary>Runs the checks of <paramref name="items"/> to the end on <paramref name="checker"/>.</summary>
        private static void CheckAll(FilterChecker checker, IEnumerable<(FilterPipeline Pipeline, PendingEvent Event)> items)
        {
            CheckStage checks = new([checker]);
            foreach ((FilterPipeline pipeline, PendingEvent e) in items)
            {
                checks.Post(pipeline, e);
            }

            checker.Start();
            checker.Complete();
            Assert.True(checker.Completion.Within(TimeSpan.FromSeconds(10)));
            Assert.Null(checker.Fault);
        }

        [Fact]
        public void Value_removals_marked_as_following_a_delete_are_skipped_without_a_search()
        {
            using CancellationTokenSource session = new();
            FilterPipeline pipeline = Unstarted(Users, session);
            ConcurrentQueue<string> searched = new();
            using FilterChecker checker = new(null, null, NullLogger.Instance, session)
            {
                CheckOverride = (_, change, _) =>
                {
                    searched.Enqueue(change.Attribute!.RemovedValues.Single());
                    return Task.FromResult(FilterCheckResult.Match);
                },
            };
            const string dn = "cn=nicole,ou=users,o=x";

            CheckAll(checker, [(pipeline, MailRemoved(dn, "1") with { AfterDelete = true }), (pipeline, MailRemoved(dn, "2"))]);

            Assert.Equal(["2"], searched);
            Assert.Equal(1, pipeline.Workers[0].Pending); // the removal after the delete is not reported
            pipeline.Workers[0].Dispose();
        }

        [Fact]
        public void A_delete_is_reported_without_a_search()
        {
            // Searching would find nothing, or an entry created at the same DN since, whose answer is not about this one.
            using CancellationTokenSource session = new();
            FilterPipeline pipeline = Unstarted(Users, session);
            int searches = 0;
            using FilterChecker checker = new(null, null, NullLogger.Instance, session)
            {
                CheckOverride = (_, _, _) =>
                {
                    _ = Interlocked.Increment(ref searches);
                    return Task.FromResult(FilterCheckResult.NoMatch);
                },
            };

            CheckAll(checker, [(pipeline, Deleted("cn=nicole,ou=users,o=x"))]);

            Assert.Equal(0, searches);
            Assert.Equal(1, pipeline.Workers[0].Pending);
            pipeline.Workers[0].Dispose();
        }

        [Fact]
        public void Filters_with_the_same_ldap_filter_share_one_search_per_event()
        {
            using CancellationTokenSource session = new();
            FilterPipeline users = Unstarted(Users, session);
            FilterPipeline sameFilter = Unstarted(new FilterOptions { Name = "same", BaseDn = "o=x", LdapFilter = Users.LdapFilter }, session);
            FilterPipeline otherFilter = Unstarted(new FilterOptions { Name = "other", BaseDn = "o=x", LdapFilter = "(title=y)" }, session);
            ConcurrentQueue<string> searched = new();
            using FilterChecker checker = new(null, null, NullLogger.Instance, session)
            {
                CheckOverride = (pipeline, _, _) =>
                {
                    searched.Enqueue(pipeline.LdapFilter);
                    return Task.FromResult(pipeline.LdapFilter == Users.LdapFilter ? FilterCheckResult.Match : FilterCheckResult.NoMatch);
                },
            };
            const string dn = "cn=nicole,ou=users,o=x";
            PendingEvent first = Mail(dn, "1");
            PendingEvent second = Mail(dn, "2");
            IEnumerable<(FilterPipeline, PendingEvent)> Each(PendingEvent e) =>
                [(users, e with { DeliveryId = Guid.NewGuid() }), (otherFilter, e with { DeliveryId = Guid.NewGuid() }), (sameFilter, e with { DeliveryId = Guid.NewGuid() })];

            CheckAll(checker, [.. Each(first), .. Each(second)]);

            Assert.Equal([Users.LdapFilter, "(title=y)", Users.LdapFilter, "(title=y)"], searched); // once per event and filter
            Assert.Equal(2, users.Workers[0].Pending);
            Assert.Equal(2, sameFilter.Workers[0].Pending);
            Assert.Equal(0, otherFilter.Workers[0].Pending);
            foreach (FilterPipeline pipeline in new[] { users, sameFilter, otherFilter })
            {
                pipeline.Workers[0].Dispose();
            }
        }

        [Fact]
        public void An_entry_that_cannot_be_read_is_reported_to_each_filter_sharing_the_search()
        {
            // The search is shared, the warning is not: each filter's trace file says why its change came on scope alone.
            using CancellationTokenSource session = new();
            FilterPipeline users = Unstarted(Users, session);
            FilterPipeline sameFilter = Unstarted(new FilterOptions { Name = "same", BaseDn = "o=x", LdapFilter = Users.LdapFilter }, session);
            int searches = 0;
            FilterTagLogger logger = new();
            using FilterChecker checker = new(null, null, logger, session)
            {
                CheckOverride = (_, _, _) =>
                {
                    _ = Interlocked.Increment(ref searches);
                    return Task.FromResult(FilterCheckResult.Unreadable);
                },
            };
            PendingEvent e = Mail("cn=nicole,ou=users,o=x", "1");

            CheckAll(checker, [(users, e with { DeliveryId = Guid.NewGuid() }), (sameFilter, e with { DeliveryId = Guid.NewGuid() })]);

            Assert.Equal(1, searches);
            Assert.Equal(["users", "same"], logger.Lines
                .Where(static l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning && l.Message.Contains("Cannot read", StringComparison.Ordinal))
                .Select(static l => l.Filter));
            Assert.Equal(1, users.Workers[0].Pending);
            Assert.Equal(1, sameFilter.Workers[0].Pending);
            users.Workers[0].Dispose();
            sameFilter.Workers[0].Dispose();
        }

        [Fact]
        public void A_change_is_delivered_even_if_the_entry_is_deleted_while_the_receiver_is_down()
        {
            FakeDirectory directory = new();
            const string dn = "cn=nicole,ou=users,o=x";
            directory.Entries[dn] = true;
            GatedHandler receiver = new(); // down until opened
            using Harness harness = new(receiver, directory, null);
            harness.Start();

            harness.Checks.Post(harness.Pipeline, Mail(dn, "1"));
            harness.Checks.Post(harness.Pipeline, Mail(dn, "2"));
            Assert.True(receiver.Entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(SpinWait.SpinUntil(() => harness.Checker.Pending == 0, TimeSpan.FromSeconds(5))); // both checked

            directory.Entries.TryRemove(dn, out _); // deleted while the receiver is still down
            receiver.Open.Set();
            harness.Finish();

            Assert.Equal(["1", "2"], receiver.Handled.Select(c => c.AttributeChanges[0].AddedValues[0]));
        }

        [Fact]
        public void Events_that_do_not_pass_the_check_are_never_saved()
        {
            FakeDirectory directory = new();
            directory.Entries["cn=other,ou=users,o=x"] = false;
            directory.Entries["cn=nicole,ou=users,o=x"] = true;
            GatedHandler receiver = new();
            using EventSpool spool = new(this._dir, NullLogger.Instance);
            using Harness harness = new(receiver, directory, spool);
            harness.Start();

            harness.Checks.Post(harness.Pipeline, Mail("cn=other,ou=users,o=x", "no"));
            harness.Checks.Post(harness.Pipeline, Mail("cn=nicole,ou=users,o=x", "yes"));
            Assert.True(receiver.Entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

            // The rejected event was never saved: the delivered one is the spool's first row.
            PendingEvent saved = Assert.Single(spool.Load());
            Assert.Equal(1L, saved.Sequence);
            Assert.True(saved.Checked);

            receiver.Open.Set();
            harness.Finish();
            Assert.Equal(["yes"], receiver.Handled.Select(c => c.AttributeChanges[0].AddedValues[0]));
            Assert.Equal(0, spool.Count);
        }

        [Fact]
        public void Events_saved_unchecked_are_checked_when_read_back()
        {
            using (EventSpool spool = new(this._dir, NullLogger.Instance))
            {
                spool.Add(Mail("cn=kept,ou=users,o=x", "kept"));
                spool.Add(Mail("cn=other,ou=users,o=x", "skipped"));
                spool.Add(Mail("cn=checked,ou=users,o=x", "checked") with { Checked = true });
            }
            FakeDirectory directory = new();
            directory.Entries["cn=kept,ou=users,o=x"] = true;
            directory.Entries["cn=other,ou=users,o=x"] = false;
            // "cn=checked" is gone from the directory, but it passed its check before it was saved: not checked again.
            GatedHandler receiver = new();
            receiver.Open.Set();
            using EventSpool reopened = new(this._dir, NullLogger.Instance);
            using Harness harness = new(receiver, directory, reopened);
            Assert.Equal(3, harness.Pipeline.RestorePending(harness.Checks));
            Assert.Equal(3, harness.Checker.Pending); // all in saved order; "cn=checked" is not checked again
            harness.Start();
            harness.Finish();

            Assert.Equal(["kept", "checked"], receiver.Handled.Select(c => c.AttributeChanges[0].AddedValues[0])); // as saved
            Assert.All(receiver.Handled, c => Assert.True(c.Replayed));
            Assert.Equal(0, reopened.Count);
        }

        [Fact]
        public void An_entrys_events_read_back_are_delivered_in_the_order_they_were_saved_checked_or_not()
        {
            const string dn = "cn=nicole,ou=users,o=x";
            using (EventSpool spool = new(this._dir, NullLogger.Instance))
            {
                spool.Add(Mail(dn, "1"));
                spool.Add(Mail(dn, "2") with { Checked = true });
                spool.Add(Mail(dn, "3"));
            }
            FakeDirectory directory = new();
            directory.Entries[dn] = true;
            GatedHandler receiver = new();
            receiver.Open.Set();
            using EventSpool reopened = new(this._dir, NullLogger.Instance);
            using Harness harness = new(receiver, directory, reopened);
            harness.Pipeline.RestorePending(harness.Checks);
            harness.Start();
            harness.Finish();

            Assert.Equal(["1", "2", "3"], receiver.Handled.Select(c => c.AttributeChanges[0].AddedValues[0]));
        }

        /// <summary>Two DNs under ou=users,o=x whose events go to different checkers of <paramref name="checkers"/>.</summary>
        private static (string Old, string New) OnDifferentCheckers(int checkers)
        {
            for (int i = 0; ; i++)
            {
                string old = $"cn=old{i},ou=users,o=x", renamed = $"cn=new{i},ou=users,o=x";
                if (FilterPipeline.LaneOf(old, checkers) != FilterPipeline.LaneOf(renamed, checkers))
                {
                    return (old, renamed);
                }
            }
        }

        private static PendingEvent Rename(string from, string to) =>
            PendingEvent.From(ValueEvent(from, "rename") with { EventType = (int)EdirEventType.RenameEntry },
                new ClassifiedEvent(DirectoryChangeType.ModDn, to, from, null), DateTimeOffset.UtcNow);

        [Fact]
        public void A_rename_is_delivered_after_the_entrys_earlier_events_and_before_its_later_ones_on_any_checker()
        {
            (string old, string renamed) = OnDifferentCheckers(2);
            ConcurrentDictionary<string, ManualResetEventSlim> slow = new(StringComparer.OrdinalIgnoreCase);
            slow[old] = new ManualResetEventSlim(false); // the check of the old DN's modify takes a while
            GatedHandler receiver = new();
            receiver.Open.Set();
            using CancellationTokenSource session = new();
            FilterPipeline pipeline = new(Users, [new FilterWorker(Users, receiver, NullLogger.Instance, session, null)], null);
            Task<FilterCheckResult> Check(FilterPipeline g, ClassifiedEvent c, CancellationToken ct)
            {
                if (c.ChangeType == DirectoryChangeType.Modify && slow.TryGetValue(c.Dn, out ManualResetEventSlim? gate))
                {
                    gate.Wait(ct);
                }
                return Task.FromResult(FilterCheckResult.Match);
            }
            FilterChecker[] checkers = [.. Enumerable.Range(0, 2).Select(i =>
                new FilterChecker(null, null, NullLogger.Instance, session, lane: i, lanes: 2) { CheckOverride = Check })];
            CheckStage checks = new(checkers);
            pipeline.Workers[0].Start();
            foreach (FilterChecker checker in checkers)
            {
                checker.Start();
            }

            checks.Post(pipeline, Mail(old, "before"));
            checks.Post(pipeline, Rename(old, renamed));
            checks.Post(pipeline, Mail(renamed, "after"));
            Thread.Sleep(200);
            slow[old].Set();
            foreach (FilterChecker checker in checkers)
            {
                checker.Complete();
                Assert.True(checker.Completion.Within(TimeSpan.FromSeconds(10)));
            }
            pipeline.Workers[0].Complete();
            Assert.True(pipeline.Workers[0].Completion.Within(TimeSpan.FromSeconds(10)));

            Assert.Equal(["before", "rename", "after"],
                receiver.Handled.Select(c => c.ChangeType == DirectoryChangeType.ModDn ? "rename" : c.AttributeChanges[0].AddedValues[0]));
            foreach (FilterChecker checker in checkers)
            {
                checker.Dispose();
            }
            pipeline.Workers[0].Dispose();
        }

        [Fact]
        public void When_the_renames_checker_fails_the_new_dns_checker_stops_and_both_hand_back_their_events_in_order()
        {
            (string old, string renamed) = OnDifferentCheckers(2);
            GatedHandler receiver = new();
            receiver.Open.Set();
            using CancellationTokenSource session = new();
            FilterPipeline pipeline = new(Users, [new FilterWorker(Users, receiver, NullLogger.Instance, session, null)], null);
            static Task<FilterCheckResult> Check(FilterPipeline g, ClassifiedEvent c, CancellationToken ct) =>
                c.ChangeType == DirectoryChangeType.Modify && c.Dn.StartsWith("cn=old", StringComparison.Ordinal)
                    ? throw new IOException("connection lost") // a server error: it does not count against the event
                    : Task.FromResult(FilterCheckResult.Match);
            FilterChecker[] checkers = [.. Enumerable.Range(0, 2).Select(i =>
                new FilterChecker(null, null, NullLogger.Instance, session, onFault: () => { }, lane: i, lanes: 2) { CheckOverride = Check })];
            CheckStage checks = new(checkers);
            checks.Post(pipeline, Mail(old, "before"));
            checks.Post(pipeline, Rename(old, renamed));
            checks.Post(pipeline, Mail(renamed, "after"));
            pipeline.Workers[0].Start();
            foreach (FilterChecker checker in checkers)
            {
                checker.Start();
            }

            foreach (FilterChecker checker in checkers)
            {
                Assert.True(checker.Completion.Within(TimeSpan.FromSeconds(10)));
            }

            Assert.Empty(receiver.Handled);
            List<CheckItem> left = CheckStage.InOrder(checkers.Select(c => c.TakeLeftovers()));
            Assert.Equal(["before", "rename", "after"],
                left.Select(i => i.Event.Change.ChangeType == DirectoryChangeType.ModDn ? "rename" : i.Event.Change.Attribute!.AddedValues[0]));
            pipeline.Workers[0].Complete();
            foreach (FilterChecker checker in checkers)
            {
                checker.Dispose();
            }
            pipeline.Workers[0].Dispose();
        }

        [Fact]
        public void A_filter_syntax_error_does_not_count_against_the_event()
        {
            Assert.False(FilterChecker.CountsAgainstEvent(new Novell.Directory.Ldap.LdapException("bad filter", Novell.Directory.Ldap.LdapException.FilterError, null)));
        }

        [Theory]
        [InlineData("(cn=jane")]
        [InlineData("(&(cn=jane)")]
        [InlineData("(=jane)")]
        [InlineData("(cn~jane)")]
        public void A_filter_with_a_syntax_error_is_refused_at_startup(string filter)
        {
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                Filters = [new FilterOptions { Name = "users", BaseDn = "o=x", Assembly = TestPlugin.Name, LdapFilter = filter }],
            };

            string failure = Assert.Single(new SettingsValidator().Validate(null, options).Failures!);

            Assert.StartsWith("Beryllium:Filters:0:Filter (filter \"users\"): ", failure);
        }

        [Theory]
        [InlineData("(objectClass=inetOrgPerson)")]
        [InlineData("(&(objectClass=inetOrgPerson)(!(loginDisabled=TRUE)))")]
        [InlineData("objectClass=*")]
        [InlineData("")]
        public void A_valid_filter_is_accepted(string filter)
        {
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                Filters = [new FilterOptions { Name = "users", BaseDn = "o=x", Assembly = TestPlugin.Name, LdapFilter = filter }],
            };

            Assert.True(new SettingsValidator().Validate(null, options).Succeeded);
        }

        [Fact]
        public void A_stopped_checker_hands_back_what_it_did_not_check_in_order()
        {
            ManualResetEventSlim gate = new(false);
            ManualResetEventSlim entered = new(false);
            FakeDirectory directory = new();
            using Harness harness = new(new GatedHandler(), directory, null);
            FilterChecker checker = new(null, null, NullLogger.Instance, harness.Session)
            {
                CheckOverride = async (_, _, ct) =>
                {
                    entered.Set();
                    await Task.Delay(Timeout.Infinite, ct); // a check blocked until the service stops
                    return FilterCheckResult.Match;
                },
            };
            checker.Start();
            foreach (string value in new[] { "1", "2", "3" })
            {
                checker.Post(new CheckItem(harness.Pipeline, Mail("cn=nicole,ou=users,o=x", value)));
            }

            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

            harness.Session.Cancel();
            Assert.True(checker.Completion.Within(TimeSpan.FromSeconds(5)));
            checker.Post(new CheckItem(harness.Pipeline, Mail("cn=nicole,ou=users,o=x", "4"))); // arrives after the stop

            List<CheckItem> left = checker.TakeLeftovers();
            Assert.Equal(["1", "2", "3", "4"], left.Select(i => i.Event.Change.Attribute!.AddedValues[0]));
            Assert.Null(checker.Fault);
            checker.Dispose();
        }

        [Fact]
        public void Without_a_spool_an_event_whose_check_fails_is_dropped_rather_than_checked_again_next_session()
        {
            using Harness harness = new(new GatedHandler(), new FakeDirectory(), spool: null);
            FilterChecker checker = new(null, null, NullLogger.Instance, harness.Session, onFault: () => { })
            {
                CheckOverride = (_, change, _) => change.Attribute!.AddedValues[0] == "bad"
                    ? throw new InvalidOperationException("cannot check this one")
                    : Task.FromResult(FilterCheckResult.Match),
            };
            checker.Post(new CheckItem(harness.Pipeline, Mail("cn=nicole,ou=users,o=x", "bad")));
            checker.Post(new CheckItem(harness.Pipeline, Mail("cn=nicole,ou=users,o=x", "next")));
            checker.Start();

            Assert.True(checker.Completion.Within(TimeSpan.FromSeconds(5)));
            Assert.NotNull(checker.Fault);
            Assert.Equal(["next"], checker.TakeLeftovers().Select(i => i.Event.Change.Attribute!.AddedValues[0]));
            checker.Dispose();
        }

        [Fact]
        public void Events_left_unchecked_are_saved_together_in_order()
        {
            using EventSpool spool = new(this._dir, NullLogger.Instance);
            using Harness harness = new(new GatedHandler(), new FakeDirectory(), spool);
            FilterPipeline pipeline = harness.Pipeline;
            PendingEvent stored = pipeline.SaveUnchecked(Mail("cn=nicole,ou=users,o=x", "stored"));
            List<PendingEvent> left = [.. Enumerable.Range(1, 3000).Select(i => Mail($"cn=u{i},ou=users,o=x", i.ToString())).Prepend(stored)];

            Assert.Equal(3001, pipeline.SaveUnchecked(left).Count(e => e.Sequence > 0));

            List<PendingEvent> saved = spool.Load();
            Assert.Equal(left.Select(e => e.Change.Attribute!.AddedValues[0]), saved.Select(e => e.Change.Attribute!.AddedValues[0]));
            Assert.All(saved, e => Assert.False(e.Checked));
        }

        [Fact]
        public void Events_left_unchecked_without_a_spool_are_not_saved()
        {
            using Harness harness = new(new GatedHandler(), new FakeDirectory(), null);

            Assert.Equal(0, harness.Pipeline.SaveUnchecked([Mail("cn=nicole,ou=users,o=x", "1")]).Count(e => e.Sequence > 0));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(33)]
        public void FilterCheckWorkers_outside_1_to_32_are_refused(int checkers)
        {
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                FilterCheckWorkers = checkers,
                Filters = [new FilterOptions { Name = "users", BaseDn = "o=x", Assembly = TestPlugin.Name }],
            };
            ValidateOptionsResult result = new SettingsValidator().Validate(null, options);
            Assert.True(result.Failed);
            Assert.Contains($"Beryllium:FilterCheckWorkers: {checkers} is not between 1 and 32.", result.FailureMessage);
        }
    }
}