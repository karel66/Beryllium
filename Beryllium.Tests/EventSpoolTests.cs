using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests;

public sealed class EventSpoolTests : IDisposable
{
    private static readonly MonitoredSearch AllUsers = new() { Name = "users", BaseDn = "ou=users,o=x" };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-spool-" + Guid.NewGuid().ToString("N"));

    private readonly List<EventSpool> _open = [];

    public void Dispose()
    {
        foreach (var spool in _open)
            spool.Dispose();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    /// <summary>Opens the spool; closed at the end of the test (or earlier with Dispose, to "restart").</summary>
    private EventSpool Spool()
    {
        var spool = new EventSpool(_dir, NullLogger.Instance);
        _open.Add(spool);
        return spool;
    }

    private static EdirEvent ValueEvent(string value) =>
        new((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData, Perpetrator: "cn=admin,o=x",
            Entry: "cn=a,ou=users,o=x", ClassId: "inetOrgPerson", Timestamp: new EdirTimestamp(1_700_000_000, 1, 7),
            Attribute: "mail", Syntax: "1.3.6.1.4.1.1466.115.121.1.26", Value: System.Text.Encoding.UTF8.GetBytes(value));

    private static ClassifiedEvent Mail(string value) =>
        new(DirectoryChangeType.Modify, "cn=a,ou=users,o=x", null, new AttributeChange("mail", AttributeChangeKind.Added, [value], []));

    private static PendingEvent Pending(string value) =>
        PendingEvent.From(ValueEvent(value), Mail(value), new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Events_read_back_in_order_with_their_data()
    {
        var saved = Pending("a@x");
        using (var spool = Spool())
        {
            spool.Add(saved);
            spool.Add(Pending("b@x"));
        }

        var loaded = Spool().Load();

        Assert.Equal(["a@x", "b@x"], loaded.Select(e => e.Change.Attribute!.AddedValues.Single()));
        var first = loaded[0];
        Assert.True(first.Replayed);
        var change = Mail("a@x"); // lists compare by reference: put the same change on both sides
        Assert.Equal(saved with { Change = change, Sequence = first.Sequence, Replayed = true }, first with { Change = change }); // same DeliveryId too
        Assert.NotEqual(Guid.Empty, first.DeliveryId);
        Assert.NotEqual(first.DeliveryId, loaded[1].DeliveryId);
        Assert.Equal(change with { Attribute = null }, first.Change with { Attribute = null });
        Assert.Equal(change.Attribute!.Attribute, first.Change.Attribute!.Attribute);
        Assert.Equal(change.Attribute.Kind, first.Change.Attribute.Kind);
        Assert.Empty(first.Change.Attribute.RemovedValues);
        Assert.Equal("AddValue", first.TypeName);
    }

    [Fact]
    public void A_file_saved_before_delivery_ids_existed_gets_one()
    {
        using (var spool = Spool())
            spool.Add(Pending("a@x"));
        string file = Assert.Single(Directory.GetFiles(_dir, "*.json"));
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.True(json.Remove("DeliveryId"));
        File.WriteAllText(file, json.ToJsonString());

        var loaded = Assert.Single(Spool().Load());

        Assert.NotEqual(Guid.Empty, loaded.DeliveryId);
        Assert.Equal("a@x", loaded.Change.Attribute!.AddedValues.Single());
        // Not written back, so it must come out the same on the next load (a later session or restart).
        foreach (var spool in _open)
            spool.Dispose();
        Assert.Equal(loaded.DeliveryId, Assert.Single(Spool().Load()).DeliveryId);
    }

    [Fact]
    public void Removed_events_are_gone_and_numbering_continues_after_a_restart()
    {
        PendingEvent b;
        using (var spool = Spool())
        {
            var a = spool.Add(Pending("a@x"));
            b = spool.Add(Pending("b@x"));
            spool.Remove(a);
        }

        var restarted = Spool();
        var c = restarted.Add(Pending("c@x"));

        Assert.True(c.Sequence > b.Sequence);
        Assert.Equal(["b@x", "c@x"], restarted.Load().Select(e => e.Change.Attribute!.AddedValues.Single()));
    }

    [Fact]
    public void Unfinished_writes_are_dropped_and_unreadable_files_set_aside()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "0000000000000000001.json.tmp"), "{");
        File.WriteAllText(Path.Combine(_dir, "0000000000000000002.json"), "not json");

        var spool = Spool();
        Assert.Empty(spool.Load());

        Assert.False(File.Exists(Path.Combine(_dir, "0000000000000000001.json.tmp")));
        Assert.True(File.Exists(Path.Combine(_dir, "0000000000000000002.json.bad")));
        Assert.Equal(0, spool.Count);
    }

    [Fact]
    public void Handled_events_leave_the_spool()
    {
        var spool = Spool();
        var handler = new RecordingHandler();
        using var session = new CancellationTokenSource();
        using var worker = new FilterWorker(AllUsers, handler, null, null, NullLogger.Instance, session, spool: spool);
        worker.Start();
        worker.Post(ValueEvent("a@x"), Mail("a@x"));
        worker.Post(ValueEvent("b@x"), Mail("b@x"));
        worker.Complete();

        Assert.True(worker.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, handler.Changes.Count);
        Assert.All(handler.Changes, c => Assert.False(c.Replayed));
        Assert.Equal(0, spool.Count);
    }

    [Fact]
    public void Events_not_handled_when_the_session_ends_are_replayed_by_the_next_worker_first()
    {
        var spool = Spool();
        var blocking = new BlockingHandler();
        using (var session = new CancellationTokenSource())
        using (var worker = new FilterWorker(AllUsers, blocking, null, null, NullLogger.Instance, session, spool: spool))
        {
            worker.Start();
            worker.Post(ValueEvent("a@x"), Mail("a@x")); // the handler is inside this one when the session ends
            worker.Post(ValueEvent("b@x"), Mail("b@x")); // still queued
            Assert.True(blocking.Entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            session.Cancel();
            Assert.True(worker.Join(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal(2, spool.Count);
        var savedIds = spool.Load().Select(e => e.DeliveryId).ToList();

        var handler = new RecordingHandler();
        using var next = new CancellationTokenSource();
        using var nextWorker = new FilterWorker(AllUsers, handler, null, null, NullLogger.Instance, next, spool: spool);
        Assert.Equal(2, nextWorker.RestorePending());
        nextWorker.Start();
        nextWorker.Post(ValueEvent("c@x"), Mail("c@x"));
        nextWorker.Complete();

        Assert.True(nextWorker.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal(["a@x", "b@x", "c@x"], handler.Changes.Select(c => c.AttributeChanges.Single().AddedValues.Single()));
        Assert.Equal([true, true, false], handler.Changes.Select(c => c.Replayed));
        // A replayed change keeps the id it was queued with; every change has its own.
        Assert.Equal(savedIds, handler.Changes.Take(2).Select(c => c.DeliveryId));
        Assert.Equal(3, handler.Changes.Select(c => c.DeliveryId).Where(id => id != Guid.Empty).Distinct().Count());
        Assert.Equal(new DateTimeOffset(1_700_000_000 * TimeSpan.TicksPerSecond + DateTimeOffset.UnixEpoch.Ticks, TimeSpan.Zero),
            handler.Changes[0].EventTime);
        Assert.Equal("cn=admin,o=x", handler.Changes[0].Perpetrator);
        Assert.Equal(0, spool.Count);
    }

    [Fact]
    public void Failures_are_counted_per_event_until_it_is_removed()
    {
        var spool = Spool();
        var a = spool.Add(Pending("a@x"));
        var b = spool.Add(Pending("b@x"));

        Assert.Equal(1, spool.RecordFailure(a));
        Assert.Equal(2, spool.RecordFailure(a));
        Assert.Equal(1, spool.RecordFailure(b));
        spool.Remove(a);
        Assert.Equal(1, spool.RecordFailure(a));
    }

    [Fact]
    public void A_second_process_cannot_open_the_same_folder()
    {
        Spool();
        var ex = Assert.Throws<InvalidOperationException>(() => new EventSpool(_dir, NullLogger.Instance));
        Assert.Contains("in use by another Beryllium process", ex.Message);
    }

    [Fact]
    public void New_events_never_reuse_the_number_of_a_set_aside_file()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "0000000000000000005.json.bad"), "not json");

        var e = Spool().Add(Pending("a@x"));

        Assert.Equal(6, e.Sequence);
    }

    [Fact]
    public void An_unfinished_write_that_cannot_be_deleted_does_not_stop_the_spool()
    {
        Directory.CreateDirectory(_dir);
        string tmp = Path.Combine(_dir, "0000000000000000003.json.tmp");
        File.WriteAllText(tmp, "{");

        using (new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.None)) // held by "antivirus"
        {
            var spool = Spool();
            Assert.Empty(spool.Load());
            Assert.Equal(4, spool.Add(Pending("a@x")).Sequence); // its number is not reused
        }
    }

    [Fact]
    public void A_file_that_cannot_be_opened_is_skipped_this_session_only()
    {
        using (var spool = Spool())
        {
            spool.Add(Pending("a@x"));
            spool.Add(Pending("b@x"));
        }
        var spoolAgain = Spool();
        string first = Directory.GetFiles(_dir, "*.json").Order().First();

        List<PendingEvent> loaded;
        using (new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.None)) // held by "antivirus"
            loaded = spoolAgain.Load();

        Assert.Equal(["b@x"], loaded.Select(e => e.Change.Attribute!.AddedValues.Single()));
        Assert.True(File.Exists(first)); // not renamed to .bad: it is tried again next time
        Assert.Equal(2, spoolAgain.Load().Count);
    }

    [Fact]
    public void A_folder_name_never_contains_path_characters() =>
        Assert.Equal("a_b_c", EventSpool.FolderName("a/b\\c"));

    [Fact]
    public void A_relative_folder_is_taken_from_the_program_folder()
    {
        var options = new BerylliumOptions { PendingEventsDirectory = "pending" };
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "pending"), options.EffectivePendingEventsDirectory);
        Assert.True(new BerylliumOptions().PersistPendingEvents);
        Assert.EndsWith(Path.Combine("Beryllium", "PendingEvents"), new BerylliumOptions().EffectivePendingEventsDirectory);
    }

    private sealed class RecordingHandler : IDirectoryChangeHandler
    {
        public List<DirectoryChangeEvent> Changes { get; } = [];

        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
        {
            Changes.Add(change);
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingHandler : IDirectoryChangeHandler
    {
        public ManualResetEventSlim Entered { get; } = new();

        public async Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
        {
            Entered.Set();
            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}
