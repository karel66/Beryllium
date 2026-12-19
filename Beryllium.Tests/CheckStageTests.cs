using System.Collections.Concurrent;

using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests;

/// <summary>
/// The two stages: events are checked against the LDAP filter as they arrive, and only those that pass are saved and
/// delivered, so a slow receiver neither delays the check nor lets later directory changes hide earlier events.
/// </summary>
public sealed class CheckStageTests : IDisposable
{
    private static readonly MonitoredSearch Users = new() { Name = "users", BaseDn = "ou=users,o=x", Filter = "(title=x)" };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-checks-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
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

        public Task<FilterCheck> Check(FilterGroup group, ClassifiedEvent change, CancellationToken ct) =>
            Task.FromResult(!Entries.TryGetValue(change.Dn, out bool matches) ? FilterCheck.Gone
                : matches ? FilterCheck.Match : FilterCheck.NoMatch);
    }

    private sealed class Pipeline : IDisposable
    {
        public readonly CancellationTokenSource Session = new();
        public readonly FilterGroup Group;
        public readonly FilterChecker Checker;
        public readonly CheckStage Checks;

        public Pipeline(IFilterHandler handler, FakeDirectory directory, EventSpool? spool)
        {
            Group = new FilterGroup(Users, [new FilterWorker(Users, handler, NullLogger.Instance, Session, spool)], spool);
            Checker = new FilterChecker(null, null, NullLogger.Instance, Session) { CheckOverride = directory.Check };
            Checks = new CheckStage([Checker]);
        }

        public void Start()
        {
            Group.Lanes[0].Start();
            Checker.Start();
        }

        public void Finish()
        {
            Checker.Complete();
            Assert.True(Checker.Completion.Within(TimeSpan.FromSeconds(10)));
            Group.Lanes[0].Complete();
            Assert.True(Group.Lanes[0].Completion.Within(TimeSpan.FromSeconds(10)));
        }

        public void Dispose()
        {
            Checker.Dispose();
            Group.Lanes[0].Dispose();
            Session.Dispose();
        }
    }

    private sealed class GatedHandler : IFilterHandler
    {
        public readonly ManualResetEventSlim Open = new(false);
        public readonly ManualResetEventSlim Entered = new(false);
        public readonly ConcurrentQueue<DirectoryChangeEvent> Handled = new();

        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
        {
            Entered.Set();
            Open.Wait(ct);
            Handled.Enqueue(change);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void A_change_is_delivered_even_if_the_entry_is_deleted_while_the_receiver_is_down()
    {
        var directory = new FakeDirectory();
        const string dn = "cn=nicole,ou=users,o=x";
        directory.Entries[dn] = true;
        var receiver = new GatedHandler(); // down until opened
        using var pipeline = new Pipeline(receiver, directory, null);
        pipeline.Start();

        pipeline.Checks.Post(pipeline.Group, Mail(dn, "1"));
        pipeline.Checks.Post(pipeline.Group, Mail(dn, "2"));
        Assert.True(receiver.Entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(SpinWait.SpinUntil(() => pipeline.Checker.Pending == 0, TimeSpan.FromSeconds(5))); // both checked

        directory.Entries.TryRemove(dn, out _); // deleted while the receiver is still down
        receiver.Open.Set();
        pipeline.Finish();

        Assert.Equal(["1", "2"], receiver.Handled.Select(c => c.AttributeChanges[0].AddedValues[0]));
    }

    [Fact]
    public void Events_that_do_not_pass_the_check_are_never_saved()
    {
        var directory = new FakeDirectory();
        directory.Entries["cn=other,ou=users,o=x"] = false;
        directory.Entries["cn=nicole,ou=users,o=x"] = true;
        var receiver = new GatedHandler();
        using var spool = new EventSpool(_dir, NullLogger.Instance);
        using var pipeline = new Pipeline(receiver, directory, spool);
        pipeline.Start();

        pipeline.Checks.Post(pipeline.Group, Mail("cn=other,ou=users,o=x", "no"));
        pipeline.Checks.Post(pipeline.Group, Mail("cn=nicole,ou=users,o=x", "yes"));
        Assert.True(receiver.Entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        // The rejected event was never saved: the delivered one is the spool's first row.
        var saved = Assert.Single(spool.Load());
        Assert.Equal(1L, saved.Sequence);
        Assert.True(saved.Checked);

        receiver.Open.Set();
        pipeline.Finish();
        Assert.Equal(["yes"], receiver.Handled.Select(c => c.AttributeChanges[0].AddedValues[0]));
        Assert.Equal(0, spool.Count);
    }

    [Fact]
    public void Events_saved_unchecked_are_checked_when_read_back()
    {
        using (var spool = new EventSpool(_dir, NullLogger.Instance))
        {
            spool.Add(Mail("cn=kept,ou=users,o=x", "kept"));
            spool.Add(Mail("cn=other,ou=users,o=x", "skipped"));
            spool.Add(Mail("cn=checked,ou=users,o=x", "checked") with { Checked = true });
        }
        var directory = new FakeDirectory();
        directory.Entries["cn=kept,ou=users,o=x"] = true;
        directory.Entries["cn=other,ou=users,o=x"] = false;
        // "cn=checked" is gone from the directory, but it passed its check before it was saved: not checked again.
        var receiver = new GatedHandler();
        receiver.Open.Set();
        using var reopened = new EventSpool(_dir, NullLogger.Instance);
        using var pipeline = new Pipeline(receiver, directory, reopened);
        Assert.Equal(3, pipeline.Group.RestorePending(pipeline.Checks));
        Assert.Equal(2, pipeline.Checker.Pending);
        pipeline.Start();
        pipeline.Finish();

        Assert.Equal(["checked", "kept"], receiver.Handled.Select(c => c.AttributeChanges[0].AddedValues[0]));
        Assert.All(receiver.Handled, c => Assert.True(c.Replayed));
        Assert.Equal(0, reopened.Count);
    }

    [Fact]
    public void A_stopped_checker_hands_back_what_it_did_not_check_in_order()
    {
        var gate = new ManualResetEventSlim(false);
        var entered = new ManualResetEventSlim(false);
        var directory = new FakeDirectory();
        using var pipeline = new Pipeline(new GatedHandler(), directory, null);
        var checker = new FilterChecker(null, null, NullLogger.Instance, pipeline.Session)
        {
            CheckOverride = async (_, _, ct) =>
            {
                entered.Set();
                await Task.Delay(Timeout.Infinite, ct); // a check blocked until the service stops
                return FilterCheck.Match;
            },
        };
        checker.Start();
        foreach (var value in new[] { "1", "2", "3" })
        {
            checker.Post(new CheckItem(pipeline.Group, Mail("cn=nicole,ou=users,o=x", value)));
        }

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        pipeline.Session.Cancel();
        Assert.True(checker.Completion.Within(TimeSpan.FromSeconds(5)));
        checker.Post(new CheckItem(pipeline.Group, Mail("cn=nicole,ou=users,o=x", "4"))); // arrives after the stop

        var left = checker.TakeLeftovers();
        Assert.Equal(["1", "2", "3", "4"], left.Select(i => i.Event.Change.Attribute!.AddedValues[0]));
        Assert.Null(checker.Fault);
        checker.Dispose();
    }

    [Fact]
    public void Events_left_unchecked_are_saved_together_in_order()
    {
        using var spool = new EventSpool(_dir, NullLogger.Instance);
        using var pipeline = new Pipeline(new GatedHandler(), new FakeDirectory(), spool);
        var group = pipeline.Group;
        var stored = group.SaveUnchecked(Mail("cn=nicole,ou=users,o=x", "stored"));
        var left = Enumerable.Range(1, 3000).Select(i => Mail($"cn=u{i},ou=users,o=x", i.ToString())).Prepend(stored).ToList();

        Assert.Equal(3001, group.SaveUnchecked(left));

        var saved = spool.Load();
        Assert.Equal(left.Select(e => e.Change.Attribute!.AddedValues[0]), saved.Select(e => e.Change.Attribute!.AddedValues[0]));
        Assert.All(saved, e => Assert.False(e.Checked));
    }

    [Fact]
    public void Events_left_unchecked_without_a_spool_are_not_saved()
    {
        using var pipeline = new Pipeline(new GatedHandler(), new FakeDirectory(), null);

        Assert.Equal(0, pipeline.Group.SaveUnchecked([Mail("cn=nicole,ou=users,o=x", "1")]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(33)]
    public void FilterCheckWorkers_outside_1_to_32_are_refused(int checkers)
    {
        var options = new BerylliumOptions { FilterCheckWorkers = checkers };
        var result = new SettingsValidator().Validate(null, options);
        Assert.True(result.Failed);
        Assert.Contains($"Beryllium:FilterCheckWorkers: {checkers} is not between 1 and 32.", result.FailureMessage);
    }
}