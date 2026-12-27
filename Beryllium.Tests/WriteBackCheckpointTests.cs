using System.Text;
using System.Text.Json;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    /// <summary>
    /// Records a handler returned are saved with the event before they are written back, so a restart in the middle of
    /// the write-back finishes it without calling the handler again.
    /// </summary>
    public sealed class WriteBackCheckpointTests : IDisposable
    {
        private const string Jane = "cn=jane,ou=users,o=org";
        private const string Password = "S3cret-pw!";

        private static readonly DriverOptions Filter = new() { Name = "users", Filter = { BaseDn = "ou=users,o=org" }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class };

        private static readonly HandlerResponse Response = new(
            new ModifyEntry(Jane, [AttributeModification.Replace("title", "Engineer")]),
            new AddEntry("cn=staff,ou=groups,o=org", [new EntryAttribute("objectClass", "groupOfNames"), new EntryAttribute("member", Jane)]),
            new RenameEntry(Jane, "cn=jane.doe", true));

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "beryllium-checkpoint-" + Guid.NewGuid().ToString("N"));
        private readonly FakeLdap _directory = new();
        private readonly BerylliumMetrics _metrics = new();
        private readonly BerylliumOptions _options;
        private readonly LdapConnectionPool _pool;
        private int _calls;

        public WriteBackCheckpointTests()
        {
            this._directory.Add(Jane);
            this._options = new() { WriterAccount = new Credentials { User = "cn=a1,ou=accounts,o=sys", Password = "cms:pw" }, Drivers = [Filter] };
            this._pool = new LdapConnectionPool(this._options, this._directory.ConnectAsync, new FakeTimeProvider(), NullLogger.Instance, this._metrics);
        }

        public void Dispose()
        {
            this._pool.Dispose();
            this._metrics.Dispose();
            if (Directory.Exists(this._dir))
            {
                Directory.Delete(this._dir, recursive: true);
            }
        }

        private static PendingEvent Event() =>
            new((int)EdirEventType.AddValue, null, "cn=admin,o=org", "inetOrgPerson", null,
                new ClassifiedEvent(DirectoryChangeType.Modify, Jane, null, new AttributeChange("mail", AttributeChangeKind.Added, ["jane@xiam.local"], [])),
                DateTimeOffset.UtcNow) { DeliveryId = Guid.NewGuid() };

        /// <summary>The filter's handler, returning <paramref name="response"/>; a stop of <paramref name="stopOnWait"/> on its first write-back wait.</summary>
        private PluginFilterHandler Handler(HandlerResponse response, CancellationTokenSource? stopOnWait = null)
        {
            ScriptedHandler plugin = new((_, _) =>
            {
                Interlocked.Increment(ref this._calls);
                return Task.FromResult<HandlerResponse?>(response);
            });
            PluginFilterHandler handler = new(Filter, plugin, this._options, NullLogger<PluginFilterHandler>.Instance, this._metrics, this._pool)
            {
                Delay = async (_, ct) =>
                {
                    if (stopOnWait is not null)
                    {
                        await stopOnWait.CancelAsync();
                    }

                    ct.ThrowIfCancellationRequested();
                },
            };
            handler.WriteBack!.Random = static () => 0.5;
            return handler;
        }

        /// <summary>Hands one event to the filter's worker and stops the service at the write-back's first wait.</summary>
        private async Task StopDuringWriteBackAsync(HandlerResponse response)
        {
            using SpoolStore store = new(this._dir, NullLogger.Instance);
            EventSpool spool = store.For(Filter.Name);
            using CancellationTokenSource stop = new();
            using FilterWorker worker = new(Filter, this.Handler(response, stop), NullLogger.Instance, stop, spool);
            worker.Start();
            worker.Post(Event());
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(stop.IsCancellationRequested);
            spool.Flush();
        }

        /// <summary>Starts again: the filter's worker handles what is left on disk.</summary>
        private async Task RestartAsync(HandlerResponse response)
        {
            using SpoolStore store = new(this._dir, NullLogger.Instance);
            EventSpool spool = store.For(Filter.Name);
            using CancellationTokenSource stop = new();
            using FilterWorker worker = new(Filter, this.Handler(response), NullLogger.Instance, stop, spool);
            Assert.Equal(1, worker.RestorePending(spool));
            worker.Start();
            worker.Complete();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            spool.Flush();
            Assert.Empty(spool.Load());
        }

        private List<PendingEvent> Saved()
        {
            using SpoolStore store = new(this._dir, NullLogger.Instance);
            EventSpool spool = store.For(Filter.Name);
            return spool.Load();
        }

        [Fact]
        public async Task A_restart_during_the_write_back_finishes_it_without_calling_the_handler_again()
        {
            bool serverDown = true;
            this._directory.Script = op => serverDown && op.StartsWith("add ", StringComparison.Ordinal)
                ? (FakeLdap.Error(LdapException.ServerDown), false)
                : (null, false);

            await this.StopDuringWriteBackAsync(Response);

            PendingEvent left = Assert.Single(this.Saved());
            Assert.Equal(3, left.Records?.Count);
            Assert.Equal(1, left.RecordsDone); // the modify was done before the add failed

            serverDown = false;
            await this.RestartAsync(Response);

            Assert.Equal(1, this._calls);
            Assert.Equal(
                [
                    "modify cn=jane,ou=users,o=org replace:title[1]", // once: the restart goes on from the add
                    "add cn=staff,ou=groups,o=org objectClass[1],member[1]",
                    "rename cn=jane,ou=users,o=org to cn=jane.doe,ou=users,o=org",
                ], this._directory.Applied);
        }

        [Fact]
        public async Task A_stop_while_a_record_is_sent_keeps_the_records_done_before_it()
        {
            // The rename gets no answer; the service stops while it waits for one.
            bool hang = true;
            this._directory.Hangs = op => hang && op.StartsWith("rename ", StringComparison.Ordinal);
            using (SpoolStore store = new(this._dir, NullLogger.Instance))
            {
                EventSpool spool = store.For(Filter.Name);
                using CancellationTokenSource stop = new();
                using FilterWorker worker = new(Filter, this.Handler(Response), NullLogger.Instance, stop, spool);
                worker.Start();
                worker.Post(Event());
                await this._directory.Hung.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                await stop.CancelAsync();
                await worker.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                spool.Flush();
            }

            PendingEvent left = Assert.Single(this.Saved());
            Assert.Equal(2, left.RecordsDone); // the modify and the add were done; the rename was under way

            hang = false;
            await this.RestartAsync(Response);

            Assert.Equal(1, this._calls);
            Assert.Equal(
                [
                    "modify cn=jane,ou=users,o=org replace:title[1]", // once each: the restart goes on from the rename
                    "add cn=staff,ou=groups,o=org objectClass[1],member[1]",
                    "rename cn=jane,ou=users,o=org to cn=jane.doe,ou=users,o=org",
                ], this._directory.Applied);
        }

        [Fact]
        public async Task A_write_back_that_fails_because_of_a_stop_keeps_the_event()
        {
            this._directory.Script = static op => op.StartsWith("add ", StringComparison.Ordinal) ? (FakeLdap.Error(LdapException.ServerDown), false) : (null, false);
            using CancellationTokenSource stop = new();
            PluginFilterHandler handler = this.Handler(Response);
            handler.Delay = async (_, _) =>
            {
                await stop.CancelAsync();
                this._pool.Dispose(); // so the next try fails with an error of its own, not as cancelled
            };
            Task? handling = null;
            DelegateFilterHandler watched = new((change, checkpoint, ct) => handling = handler.HandleAsync(change, checkpoint, ct));
            using (SpoolStore store = new(this._dir, NullLogger.Instance))
            {
                EventSpool spool = store.For(Filter.Name);
                using FilterWorker worker = new(Filter, watched, NullLogger.Instance, stop, spool);
                worker.Start();
                worker.Post(Event());
                await worker.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                spool.Flush();
            }

            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handling!); // not an error to be judged further up
            PendingEvent left = Assert.Single(this.Saved());
            Assert.Equal((3, 1), (left.Records?.Count, left.RecordsDone)); // the modify was done before the add failed
        }

        private sealed class DelegateFilterHandler(Func<DirectoryChangeEvent, IWriteBackCheckpoint?, CancellationToken, Task> handle) : IFilterHandler
        {
            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) => handle(change, null, cancellationToken);

            public Task HandleAsync(DirectoryChangeEvent change, IWriteBackCheckpoint? checkpoint, CancellationToken cancellationToken) => handle(change, checkpoint, cancellationToken);
        }

        [Fact]
        public async Task A_pause_during_the_write_back_finishes_it_without_calling_the_new_handler()
        {
            bool hang = true;
            this._directory.Hangs = op => hang && op.StartsWith("add ", StringComparison.Ordinal);
            using SpoolStore store = new(this._dir, NullLogger.Instance);
            EventSpool spool = store.For(Filter.Name);
            using CancellationTokenSource stop = new();
            PausableHandler handler = new(Filter.Name, this.Handler(Response), NullLogger.Instance);
            using FilterWorker worker = new(Filter, handler, NullLogger.Instance, stop, spool);
            worker.Start();
            worker.Post(Event());
            await this._directory.Hung.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.True(await handler.PauseAsync(TimeSpan.FromSeconds(10)));
            hang = false;
            await handler.ResumeAsync(this.Handler(Response));
            worker.Complete();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(1, this._calls);
            Assert.Equal(
                [
                    "modify cn=jane,ou=users,o=org replace:title[1]", // once: the new handler's write-back goes on from the add
                    "add cn=staff,ou=groups,o=org objectClass[1],member[1]",
                    "rename cn=jane,ou=users,o=org to cn=jane.doe,ou=users,o=org",
                ], this._directory.Applied);
            Assert.Equal(0, spool.Count);
        }

        [Theory]
        [InlineData("userPassword;binary")]
        [InlineData("userPassword ;binary")] // a space before the options: still userPassword
        [InlineData("2.5.4.35")] // userPassword by its OID
        public async Task Records_that_set_a_password_are_not_saved_and_the_handler_gets_the_event_again_after_a_restart(string attribute)
        {
            HandlerResponse response = new(new ModifyEntry(Jane, [AttributeModification.Replace(attribute, Password)]));
            this._directory.ConnectError = FakeLdap.Error(LdapException.ConnectError);

            await this.StopDuringWriteBackAsync(response);

            PendingEvent left = Assert.Single(this.Saved());
            Assert.Null(left.Records);
            foreach (string file in Directory.GetFiles(this._dir, "*", SearchOption.AllDirectories))
            {
                byte[] bytes = File.ReadAllBytes(file);
                Assert.DoesNotContain(Password, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
                Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(Password)), Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
            }

            this._directory.ConnectError = null;
            await this.RestartAsync(response);

            Assert.Equal(2, this._calls);
        }

        [Fact]
        public void Saved_records_read_back_as_the_records_the_handler_returned()
        {
            ChangeRecord[] records =
            [
                .. Response.Records,
                new AddEntry("cn=bin,o=org", [new EntryAttribute("photo", [[0, 1, 255]])]),
                new ModifyEntry(Jane, [AttributeModification.Add("mail", "a@x"), AttributeModification.Delete("mail"), AttributeModification.Replace("title")]),
                new DeleteEntry("cn=gone,o=org"),
                new RenameEntry(Jane, "cn=jane2", false, "ou=moved,o=org"),
            ];

            string json = JsonSerializer.Serialize(records.Select(SavedRecord.From).ToList(), SpoolStore.Json);
            List<SavedRecord> read = JsonSerializer.Deserialize<List<SavedRecord>>(json, SpoolStore.Json)!;

            Assert.Equal(records.Select(Contents), read.Select(static r => Contents(r.ToRecord())));

            // Records compare their lists by reference; as <object> all properties of the record's own type are written, values included.
            static string Contents(ChangeRecord record) => record.GetType().Name + JsonSerializer.Serialize<object>(record);
        }
    }
}