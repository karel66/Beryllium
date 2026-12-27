using System.Collections.Concurrent;

using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests
{
    public sealed class EventSpoolTests : IDisposable
    {
        private static readonly DriverOptions AllUsers = new() { Name = "users", Filter = { BaseDn = "ou=users,o=x" } };

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-spool-" + Guid.NewGuid().ToString("N"));

        private readonly List<SpoolStore> _open = [];

        public void Dispose()
        {
            foreach (SpoolStore store in this._open)
            {
                store.Dispose();
            }

            if (Directory.Exists(this._dir))
            {
                Directory.Delete(this._dir, recursive: true);
            }
        }

        /// <summary>Opens the spool; closed at the end of the test.</summary>
        private EventSpool Spool()
        {
            _ = Open(out EventSpool spool);
            return spool;
        }

        /// <summary>Opens the spool and returns its store, to close it earlier ("restart").</summary>
        private SpoolStore Open(out EventSpool spool)
        {
            SpoolStore store = new(this._dir, NullLogger.Instance);
            this._open.Add(store);
            spool = store.For("");
            return store;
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
            PendingEvent saved = Pending("a@x");
            using (Open(out EventSpool spool))
            {
                spool.Add(saved);
                spool.Add(Pending("b@x"));
            }

            List<PendingEvent> loaded = Spool().Load();

            Assert.Equal(["a@x", "b@x"], loaded.Select(e => e.Change.Attribute!.AddedValues.Single()));
            PendingEvent first = loaded[0];
            Assert.True(first.Replayed);
            ClassifiedEvent change = Mail("a@x"); // lists compare by reference: put the same change on both sides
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
        public void Removed_events_are_gone_and_numbering_continues_after_a_restart()
        {
            PendingEvent b;
            using (Open(out EventSpool spool))
            {
                PendingEvent a = spool.Add(Pending("a@x"));
                b = spool.Add(Pending("b@x"));
                spool.Remove(a);
            }

            EventSpool restarted = Spool();
            PendingEvent c = restarted.Add(Pending("c@x"));

            Assert.True(c.Sequence > b.Sequence);
            Assert.Equal(["b@x", "c@x"], restarted.Load().Select(e => e.Change.Attribute!.AddedValues.Single()));
        }

        [Fact]
        public void Handled_events_leave_the_spool()
        {
            EventSpool spool = Spool();
            CapturingHandler handler = new();
            using CancellationTokenSource session = new();
            using FilterWorker worker = new(AllUsers, handler, NullLogger.Instance, session, spool: spool);
            worker.Start();
            worker.Post(ValueEvent("a@x"), Mail("a@x"));
            worker.Post(ValueEvent("b@x"), Mail("b@x"));
            worker.Complete();

            Assert.True(worker.Completion.Within(TimeSpan.FromSeconds(10)));
            Assert.Equal(2, handler.Received.Count);
            Assert.All(handler.Received, c => Assert.False(c.Replayed));
            Assert.Equal(0, spool.Count);
        }

        [Fact]
        public void Events_not_handled_when_the_session_ends_are_replayed_by_the_next_worker_first()
        {
            EventSpool spool = Spool();
            BlockingHandler blocking = new();
            using (CancellationTokenSource session = new())
            using (FilterWorker worker = new(AllUsers, blocking, NullLogger.Instance, session, spool: spool))
            {
                worker.Start();
                worker.Post(ValueEvent("a@x"), Mail("a@x")); // the handler is inside this one when the session ends
                worker.Post(ValueEvent("b@x"), Mail("b@x")); // still queued
                Assert.True(blocking.Entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
                session.Cancel();
                Assert.True(worker.Completion.Within(TimeSpan.FromSeconds(10)));
            }
            Assert.Equal(2, spool.Count);
            List<Guid> savedIds = [.. spool.Load().Select(e => e.DeliveryId)];

            CapturingHandler handler = new();
            using CancellationTokenSource next = new();
            using FilterWorker nextWorker = new(AllUsers, handler, NullLogger.Instance, next, spool: spool);
            Assert.Equal(2, nextWorker.RestorePending(spool));
            nextWorker.Start();
            nextWorker.Post(ValueEvent("c@x"), Mail("c@x"));
            nextWorker.Complete();

            Assert.True(nextWorker.Completion.Within(TimeSpan.FromSeconds(10)));
            Assert.Equal(["a@x", "b@x", "c@x"], handler.Received.Select(c => c.AttributeChanges.Single().AddedValues.Single()));
            Assert.Equal([true, true, false], handler.Received.Select(c => c.Replayed));
            // A replayed change keeps the id it was queued with; every change has its own.
            Assert.Equal(savedIds, handler.Received.Take(2).Select(c => c.DeliveryId));
            Assert.Equal(3, handler.Received.Select(c => c.DeliveryId).Where(id => id != Guid.Empty).Distinct().Count());
            Assert.Equal(new DateTimeOffset(1_700_000_000 * TimeSpan.TicksPerSecond + DateTimeOffset.UnixEpoch.Ticks, TimeSpan.Zero),
                handler.Received[0].EventTime);
            Assert.Equal("cn=admin,o=x", handler.Received[0].Perpetrator);
            Assert.Equal(0, spool.Count);
        }

        [Fact]
        public void A_second_process_cannot_open_the_same_folder()
        {
            Spool();
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => new SpoolStore(this._dir, NullLogger.Instance));
            Assert.Contains("in use by another Beryllium process", ex.Message);
        }

        [Fact]
        public void A_saved_event_is_committed_before_Add_returns()
        {
            EventSpool spool = Spool();
            PendingEvent e = spool.Add(Pending("a@x"));

            // Another connection (as after a crash) sees it, although the store is still open and has not closed anything.
            Assert.Equal(1, Rows("SELECT COUNT(*) FROM events WHERE seq = " + e.Sequence));
        }

        [Fact]
        public void Removes_not_waited_for_are_committed_when_the_store_closes()
        {
            using (Open(out EventSpool spool))
            {
                PendingEvent a = spool.Add(Pending("a@x"));
                spool.Add(Pending("b@x"));
                spool.Remove(a);
            }
            Assert.Equal(["b@x"], Spool().Load().Select(e => e.Change.Attribute!.AddedValues.Single()));
        }

        [Fact]
        public void Concurrent_saves_are_batched_and_all_kept_in_order_per_thread()
        {
            EventSpool spool = Spool();
            ConcurrentDictionary<int, List<long>> saved = new();
            Parallel.For(0, 8, t =>
            {
                List<long> mine = saved.GetOrAdd(t, _ => []);
                for (int i = 0; i < 200; i++)
                {
                    mine.Add(spool.Add(Pending($"{t}-{i}@x")).Sequence);
                }
            });

            Assert.Equal(1600, spool.Count);
            Assert.All(saved.Values, seqs => Assert.Equal(seqs.Order(), seqs));
            List<PendingEvent> loaded = spool.Load();
            Assert.Equal(loaded.Select(e => e.Sequence).Order(), loaded.Select(e => e.Sequence));
        }

        [Fact]
        public void A_callback_that_throws_does_not_stop_the_writer()
        {
            using SpoolStore store = new(this._dir, NullLogger.Instance);
            store.AfterCommitted(static () => throw new InvalidOperationException("callback"));

            _ = store.Insert("users", "next");

            Assert.Equal(1, store.Count("users"));
        }

        [Fact]
        public void Each_filter_sees_only_its_own_events()
        {
            using SpoolStore store = new(this._dir, NullLogger.Instance);
            EventSpool users = store.For("users");
            EventSpool groups = store.For("groups");
            users.Add(Pending("u@x"));
            groups.Add(Pending("g@x"));
            groups.Add(Pending("g2@x"));

            Assert.Equal(["u@x"], users.Load().Select(e => e.Change.Attribute!.AddedValues.Single()));
            Assert.Equal(2, groups.Count);
            Assert.Equal((Pending: 1, Poison: 0), store.Counts()["users"]);
            Assert.Equal((Pending: 2, Poison: 0), store.Counts()["groups"]);
        }

        [Fact]
        public void Events_that_cannot_be_read_back_move_to_poison_events()
        {
            PendingEvent a, b;
            using (Open(out EventSpool spool))
            {
                a = spool.Add(Pending("a@x"));
                b = spool.Add(Pending("b@x"));
                spool.Add(Pending("c@x"));
            }
            Execute($"UPDATE events SET body = '{{\"was\":\"a@x\"}}' WHERE seq = {a.Sequence}");
            Execute($"UPDATE events SET body = 'not json' WHERE seq = {b.Sequence}");

            SpoolStore store = Open(out EventSpool reopened);
            Assert.Equal(["c@x"], reopened.Load().Select(e => e.Change.Attribute!.AddedValues.Single()));
            Assert.Equal(1, reopened.Count);
            store.Dispose();
            Assert.Equal(2, Rows("SELECT COUNT(*) FROM poison_events"));
            Assert.Equal(1, Rows("SELECT COUNT(*) FROM poison_events WHERE reason LIKE 'Cannot be read: %' AND body LIKE '%a@x%'"));
            Assert.Equal((Pending: 1, Poison: 2), SpoolStore.CountsOf(this._dir)![""]); // c@x still pending
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("""{"Change":{}}""")]
        [InlineData("""{"Change":{"Dn":""}}""")]
        public void An_event_without_a_DN_moves_to_poison_events(string body)
        {
            // The DN picks the worker, so such an event would stop the service each time it starts.
            SpoolStore store = Open(out EventSpool spool);
            _ = store.Insert("", body);

            Assert.Empty(spool.Load());

            store.Flush();
            Assert.Equal((Pending: 0, Poison: 1), SpoolStore.CountsOf(this._dir)![""]);
        }

        [Fact]
        public void Reading_the_counts_leaves_the_database_files_as_they_are()
        {
            // The files of a service that stopped without closing the store: its last events are only in the WAL file.
            EventSpool spool = Spool();
            spool.Add(Pending("a@x"));
            string copy = Path.Combine(this._dir, "copy");
            Directory.CreateDirectory(copy);
            foreach (string file in Directory.GetFiles(this._dir, "pending.db*"))
            {
                File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
            }
            string wal = Path.Combine(copy, "pending.db-wal");
            long walLength = new FileInfo(wal).Length;
            Assert.True(walLength > 0);

            Assert.Equal((Pending: 1, Poison: 0), SpoolStore.CountsOf(copy)![""]);

            // A read-write reader would fold the WAL into pending.db as it closed (the last connection checkpoints).
            Assert.Equal(walLength, new FileInfo(wal).Length);
        }

        [Fact]
        public void Counts_can_be_read_while_the_service_has_the_store_open()
        {
            EventSpool spool = Spool();
            spool.Add(Pending("a@x"));
            Assert.Equal((Pending: 1, Poison: 0), SpoolStore.CountsOf(this._dir)![""]);
            Assert.Null(SpoolStore.CountsOf(Path.Combine(this._dir, "none")));
        }

        [Fact]
        public void A_damaged_database_is_reported_and_releases_the_folder()
        {
            Directory.CreateDirectory(this._dir);
            File.WriteAllText(Path.Combine(this._dir, SpoolStore.DatabaseName), new string('x', 4096));

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => new SpoolStore(this._dir, NullLogger.Instance));
            Assert.Contains("cannot be opened", ex.Message);
            File.Delete(Path.Combine(this._dir, SpoolStore.DatabaseName)); // moved aside: the folder is usable again
            Spool().Add(Pending("a@x"));
        }

        [Fact]
        public void A_closed_store_refuses_saves_with_an_IO_error()
        {
            Open(out EventSpool spool).Dispose();
            Assert.Throws<IOException>(() => spool.Add(Pending("a@x")));
            spool.Remove(Pending("a@x") with { Sequence = 1 }); // ignored
        }

        private static PendingEvent WithRecords(PendingEvent e, int count) =>
            e with { Records = [.. Enumerable.Range(1, count).Select(i => SavedRecord.From(new DeleteEntry($"cn=r{i},o=x")))] };

        [Fact]
        public void Write_back_progress_is_saved_without_rewriting_the_event()
        {
            // The event holds all the records a handler returned, maybe thousands: rewriting it after each one would cost
            // the square of their number.
            using (Open(out EventSpool spool))
            {
                PendingEvent saved = spool.Add(WithRecords(Pending("a@x"), 3));
                string body = this.Body(saved.Sequence);

                spool.SaveProgress(saved, 2);
                spool.Flush();

                Assert.Equal(body, this.Body(saved.Sequence));
            }

            Assert.Equal(2, Assert.Single(Spool().Load()).RecordsDone);
        }

        [Fact]
        public void Rewriting_or_removing_an_event_drops_its_progress()
        {
            using (Open(out EventSpool spool))
            {
                PendingEvent a = spool.Add(WithRecords(Pending("a@x"), 3));
                PendingEvent b = spool.Add(WithRecords(Pending("b@x"), 3));
                spool.SaveProgress(a, 2);
                spool.SaveProgress(b, 1);

                _ = spool.UpdateAsync(WithRecords(a, 5)); // the records saved again: written back from the first
                spool.Remove(b);
                spool.Flush();
            }

            Assert.Equal(0, Assert.Single(Spool().Load()).RecordsDone);
            Assert.Equal(0, this.Rows("SELECT COUNT(*) FROM progress"));
        }

        private string Body(long sequence)
        {
            using SqliteConnection db = new($"Data Source={Path.Combine(this._dir, SpoolStore.DatabaseName)};Pooling=False");
            db.Open();
            using SqliteCommand cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT body FROM events WHERE seq = {sequence}";
            return (string)cmd.ExecuteScalar()!;
        }

        private long Rows(string sql)
        {
            using SqliteConnection db = new($"Data Source={Path.Combine(this._dir, SpoolStore.DatabaseName)};Pooling=False");
            db.Open();
            using SqliteCommand cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return (long)cmd.ExecuteScalar()!;
        }

        private void Execute(string sql)
        {
            using SqliteConnection db = new($"Data Source={Path.Combine(this._dir, SpoolStore.DatabaseName)};Pooling=False");
            db.Open();
            using SqliteCommand cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        [Fact]
        public void A_relative_folder_is_taken_from_the_program_folder()
        {
            BerylliumOptions options = new() { PendingEventsDirectory = "pending" };
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "pending"), options.EffectivePendingEventsDirectory);
            Assert.True(new BerylliumOptions().PersistPendingEvents);
            Assert.EndsWith(Path.Combine("Beryllium", "PendingEvents"), new BerylliumOptions().EffectivePendingEventsDirectory);
        }

        [Fact]
        public void An_error_that_rolls_the_whole_batch_back_leaves_nothing_on_disk_that_was_reported_as_failed()
        {
            // SQLite ends the transaction itself on some errors (disk full, I/O error); a trigger does the same here. What
            // follows in the batch must not be saved on its own, outside the transaction, and then be reported as failed.
            using SpoolStore store = new(this._dir, NullLogger.Instance);
            using (SqliteConnection db = new($"Data Source={store.DatabasePath};Pooling=False"))
            {
                db.Open();
                using SqliteCommand trigger = db.CreateCommand();
                trigger.CommandText = "CREATE TRIGGER full BEFORE INSERT ON events WHEN NEW.body = 'boom' BEGIN SELECT RAISE(ROLLBACK, 'disk full'); END";
                _ = trigger.ExecuteNonQuery();
            }
            using ManualResetEventSlim entered = new(), queued = new();
            ConcurrentQueue<string> committed = new(), failed = new();
            store.AfterCommitted(() => // holds the writer, so that the next ones are one batch
            {
                entered.Set();
                _ = queued.Wait(TimeSpan.FromSeconds(10));
            });
            try
            {
                // Not before the writer is held: it could take the first of them into the batch it is on.
                Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
                foreach (string body in new[] { "before", "boom", "after" })
                {
                    store.Insert("users", body, _ => committed.Enqueue(body), ex => failed.Enqueue($"{body}: {ex.GetType().Name} {ex.Message.Contains("disk full", StringComparison.Ordinal)}"));
                }
            }
            finally
            {
                queued.Set();
            }
            store.Flush();

            Assert.Empty(committed);
            Assert.Equal(["before: IOException True", "boom: IOException True", "after: IOException True"], failed);
            Assert.Equal(0, store.Count("users"));

            _ = store.Insert("users", "later"); // and it goes on
            Assert.Equal(1, store.Count("users"));
        }
    }
}