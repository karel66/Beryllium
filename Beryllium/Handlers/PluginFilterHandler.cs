using System.Text;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Ldap;
using Beryllium.Logging;
using Beryllium.Options;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Delivers a filter's changes to its handler (the <see cref="IDirectoryChangeHandler"/> of its assembly): logs each
    /// change, then calls the handler.
    /// <list type="bullet">
    /// <item>It returns: delivered. The change records it returned are written back to eDirectory as the WriterAccount
    /// (<see cref="WriteBack"/>, see <see cref="WriteBackAsync"/>).</item>
    /// <item>It throws <see cref="TransientHandlerException"/>: tried again, waiting 1 second, then twice as long each
    /// time up to <see cref="HandlersOptions.MaxRetryDelaySeconds"/> (or at least the exception's
    /// <see cref="TransientHandlerException.RetryAfter"/>), randomized by ±25 %, for as long as it takes. The filter's
    /// later events wait meanwhile, so the order is kept; they are kept in the pending-events store. One instance serves
    /// all workers of a filter, and the wait holds them all (<see cref="RetryGate"/>): when it is over, one worker
    /// tries its event as a probe and the others go on once it gets through.</item>
    /// <item>It throws anything else: logged as an error, and the event is dropped, so one event the handler cannot take
    /// does not stop the filter.</item>
    /// </list>
    /// When the service stops during a call or a wait, the event stays pending and is handed over again later, so a
    /// handler may get an event twice; <see cref="DirectoryChangeEvent.DeliveryId"/> lets it recognise repeats. Once the
    /// handler has returned records, they are saved with the event before they are written back
    /// (<see cref="IWriteBackCheckpoint"/>), so a stop during the write-back finishes it after the restart without calling
    /// the handler again; records that set a password attribute are not saved, since password values never go to disk.
    /// </summary>
    public sealed class PluginFilterHandler : IFilterHandler, IAsyncDisposable
    {
        private const int MaxValueLength = 200;

        private readonly FilterOptions _filter;
        private readonly IDirectoryChangeHandler _handler;
        private readonly ILogger _logger;
        private readonly BerylliumMetrics? _metrics;
        private readonly RetryGate _gate;
        private readonly WriteBack? _writeBack;
        private readonly BerylliumOptions _options;
        private readonly TimeProvider _time;

        /// <summary>The plugin's class, which the log names (this class only wraps it).</summary>
        public string Name => this._handler.GetType().FullName ?? this._handler.GetType().Name;

        public PluginFilterHandler(FilterOptions filter, IDirectoryChangeHandler handler, BerylliumOptions options,
            ILogger<PluginFilterHandler> logger, BerylliumMetrics? metrics = null, LdapConnectionPool? pool = null,
            TimeProvider? time = null)
        {
            this._filter = filter;
            this._handler = handler;
            this._logger = logger;
            this._metrics = metrics;
            this._time = time ?? TimeProvider.System;
            TimeSpan maxDelay = TimeSpan.FromSeconds(Math.Max(1, options.Handlers.MaxRetryDelaySeconds));
            this._gate = new RetryGate(maxDelay) { Time = this._time };
            this.Delay = (wait, ct) => Task.Delay(wait, this._time, ct);
            this._options = options;
            if (pool is { CanWrite: true })
            {
                this._writeBack = new WriteBack(pool, logger, metrics, maxDelay);
            }
        }

        /// <summary>The filter's own handler.</summary>
        public IDirectoryChangeHandler Handler => this._handler;

        /// <summary>The write-back, or null when the WriterAccount has no password (tests set its randomness).</summary>
        internal WriteBack? WriteBack => this._writeBack;

        /// <summary>Waits between attempts; the tests replace it so they need not wait.</summary>
        internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; }

        /// <summary>The filter's circuit breaker, shared by its workers (tests set its clock and randomness).</summary>
        internal RetryGate Gate => this._gate;

        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) =>
            HandleAsync(change, null, cancellationToken);

        public async Task HandleAsync(DirectoryChangeEvent change, IWriteBackCheckpoint? checkpoint, CancellationToken cancellationToken)
        {
            // Everything logged while the change is handled, the handler's own lines included, names the filter, so the
            // filter's trace file (FilterOptions.TraceFile) gets it. The handler's lines carry no filter name otherwise.
            using IDisposable? scope = this._logger.BeginScope(new Dictionary<string, object> { [FileLogging.FilterProperty] = this._filter.Name });
            if (checkpoint?.Records is { } saved)
            {
                this._logger.LogInformation("[{Filter}] Writing back the {Count} record(s) saved for {ChangeType} {Dn} ({DeliveryId}) before the restart, " +
                    "from record {Next}; the handler is not called again", this._filter.Name, saved.Count, change.ChangeType, change.Dn,
                    change.DeliveryId, checkpoint.CompletedCount + 1);
                await ApplyAsync(change, saved, checkpoint.CompletedCount, checkpoint, cancellationToken);
                return;
            }

            this._logger.LogInformation(
                "[{Filter}] {ChangeType} ({EventType}) {Dn}{PreviousDn}{Details} by {Perpetrator} at {ChangeTime:u} (event {EventId})",
                change.FilterName,
                change.ChangeType,
                change.EventType,
                change.Dn,
                change.PreviousDn is null ? "" : $" (was {change.PreviousDn})",
                Describe(change.AttributeChanges),
                change.Perpetrator ?? "?",
                change.ChangeTime,
                change.EventId);

            for (int attempt = 1; ; attempt++)
            {
                RetryGate.Pass pass = await this._gate.EnterAsync(this.Delay, cancellationToken);
                if (attempt > 1)
                {
                    this._metrics?.Retrying(this._filter.Name); // after the wait: a stop during it means no retry
                }
                if (pass.IsProbe)
                {
                    this._logger.LogDebug("[{Filter}] Probing the handler with {ChangeType} {Dn}", this._filter.Name, change.ChangeType, change.Dn);
                }

                HandlerResponse? response;
                long startedAt = this._time.GetTimestamp();
                try
                {
                    response = await this._handler.HandleAsync(change, cancellationToken);
                }
                catch (TransientHandlerException ex)
                {
                    this._metrics?.HandlerEnded(this._filter.Name, "retry", this._time.GetElapsedTime(startedAt));
                    TimeSpan wait = this._gate.Failed(pass, ex.RetryAfter);
                    this._logger.Log(attempt == 1 ? LogLevel.Warning : LogLevel.Error,
                        "[{Filter}] The handler could not take {ChangeType} {Dn} for now (attempt {Attempt}): {Failure}. Trying again in {Wait}.",
                        this._filter.Name, change.ChangeType, change.Dn, attempt, ex.Message, wait);
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // The handler works, it just cannot take this event: like a success, it closes the gate.
                    this._metrics?.HandlerEnded(this._filter.Name, "failed", this._time.GetElapsedTime(startedAt));
                    this._metrics?.Dropped(this._filter.Name);
                    CloseGate();
                    this._logger.LogError(ex, "[{Filter}] The handler failed for {ChangeType} {Dn} ({EventId}). The event is dropped.",
                        this._filter.Name, change.ChangeType, change.Dn, change.EventId);
                    return;
                }
                catch
                {
                    // Stopped before the call could be judged: a probe hands over to another worker.
                    this._gate.Abandoned(pass);
                    throw;
                }

                this._metrics?.HandlerEnded(this._filter.Name, "success", this._time.GetElapsedTime(startedAt));
                this._metrics?.Delivered(this._filter.Name, change.DetectedAt);
                CloseGate();
                if (attempt > 1)
                {
                    this._logger.LogInformation("[{Filter}] Handled {ChangeType} {Dn} on attempt {Attempt}",
                        this._filter.Name, change.ChangeType, change.Dn, attempt);
                }

                // Outside the call: nothing that happens while writing back (waiting for eDirectory, a stop) can be taken
                // for a failed call and hand the event over again.
                await WriteBackAsync(change, response, checkpoint, cancellationToken);
                return;
            }
        }

        /// <summary>The handler answered with something other than a transient failure, so the filter's workers go on.</summary>
        private void CloseGate()
        {
            if (this._gate.Succeeded())
            {
                this._logger.LogInformation("[{Filter}] The handler works again; the filter's workers go on", this._filter.Name);
            }
        }

        /// <summary>
        /// Writes back the records the handler returned. Nothing happens for null or a response without records. Records
        /// are applied only when the WriterAccount has a password; otherwise none is, and the error says why (the event
        /// itself is delivered either way). They are saved with the event first (see <see cref="IWriteBackCheckpoint"/>).
        /// </summary>
        private async Task WriteBackAsync(DirectoryChangeEvent change, HandlerResponse? response, IWriteBackCheckpoint? checkpoint,
            CancellationToken cancellationToken)
        {
            if (response is null || response.Records.Count == 0)
            {
                return;
            }

            if (checkpoint is not null && this._writeBack is not null)
            {
                if (SetsPassword(response.Records))
                {
                    this._logger.LogDebug("[{Filter}] The records for {ChangeType} {Dn} set a password attribute, so they are not saved; " +
                        "after a restart during their write-back the handler gets the event again", this._filter.Name, change.ChangeType, change.Dn);
                }
                else
                {
                    await checkpoint.SaveAsync(response.Records);
                }
            }

            await ApplyAsync(change, response.Records, 0, checkpoint, cancellationToken);
        }

        /// <summary>Whether a record writes a password attribute, by any name (<see cref="BerylliumOptions.IsPasswordAttribute"/>).</summary>
        private bool SetsPassword(IReadOnlyList<ChangeRecord> records)
        {
            foreach (ChangeRecord record in records)
            {
                IEnumerable<string> names = record switch
                {
                    AddEntry add => add.Attributes.Select(static a => a.Name),
                    ModifyEntry modify => modify.Modifications.Select(static m => m.Attribute),
                    _ => [],
                };
                if (names.Any(this._options.IsPasswordAttribute))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Applies records from <paramref name="start"/> on, as the WriterAccount, when it has a password.</summary>
        private async Task ApplyAsync(DirectoryChangeEvent change, IReadOnlyList<ChangeRecord> records, int start,
            IWriteBackCheckpoint? checkpoint, CancellationToken cancellationToken)
        {
            if (this._writeBack is null)
            {
                Refuse(change, "no-password", $"no {BerylliumOptions.SectionName}:WriterAccount with a Password is set to write with; " +
                    "set its User and a Password from Beryllium.exe --protect");
                return;
            }

            try
            {
                await this._writeBack.ApplyAsync(this._filter, change, records, this.Delay, cancellationToken, start,
                    checkpoint is null ? null : checkpoint.RecordProgress);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Not an LDAP answer (those are handled per record): a bug or the library. The event was delivered, so it
                // is not handed over again; the records not applied by now are lost, and the log says so.
                this._logger.LogError(ex, "[{Filter}] Write-back for {ChangeType} {Dn} ({DeliveryId}) failed unexpectedly; records not applied by now are not tried again.",
                    this._filter.Name, change.ChangeType, change.Dn, change.DeliveryId);
            }
        }

        private void Refuse(DirectoryChangeEvent change, string reason, string why)
        {
            this._metrics?.WriteBackRefused(this._filter.Name, reason);
            this._logger.LogError("[{Filter}] The handler returned records for {ChangeType} {Dn} ({DeliveryId}) that are not applied: {Why}. Nothing was written.",
                this._filter.Name, change.ChangeType, change.Dn, change.DeliveryId, why);
        }

        internal static string Describe(IReadOnlyList<AttributeChange> changes)
        {
            StringBuilder details = new();
            foreach (AttributeChange attr in changes)
            {
                _ = details.Append(' ').Append(attr.Attribute).Append(' ').Append(attr.Kind);
                if (attr.AddedValues.Count > 0)
                {
                    _ = details.Append(" +").Append(Join(attr.AddedValues));
                }
                if (attr.RemovedValues.Count > 0)
                {
                    _ = details.Append(" -").Append(Join(attr.RemovedValues));
                }
                if (attr.Kind == AttributeChangeKind.Removed && attr.RemovedValues.Count == 0)
                {
                    _ = details.Append(" (all values)");
                }
            }
            return details.ToString();
        }

        private static string Join(IReadOnlyList<string> values) =>
            "[" + string.Join(", ", values.Select(static v => ForLog(v.Length > MaxValueLength ? v[..MaxValueLength] + "…" : v))) + "]";

        /// <summary>
        /// A value as it goes into a log line: anyone who can change an attribute in a filter's scope chooses its value, and
        /// the log writes message text as it is, so a line break in a value would start a line that looks like the
        /// service's own. CR and LF become <c>\r</c> and <c>\n</c>, other line breaks and control characters (but tab)
        /// <c>\uXXXX</c>, and a backslash is doubled, so the escapes cannot be mistaken for the value's own text.
        /// </summary>
        internal static string ForLog(string value)
        {
            if (!value.Any(static c => c == '\\' || NeedsEscape(c)))
            {
                return value;
            }

            StringBuilder text = new(value.Length + 8);
            foreach (char c in value)
            {
                _ = c switch
                {
                    '\\' => text.Append(@"\\"),
                    '\r' => text.Append(@"\r"),
                    '\n' => text.Append(@"\n"),
                    _ when NeedsEscape(c) => text.Append(@"\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture)),
                    _ => text.Append(c),
                };
            }
            return text.ToString();
        }

        private static bool NeedsEscape(char c) => (char.IsControl(c) && c != '\t') || c is '\u2028' or '\u2029';

        /// <summary>Disposes the filter's handler, if it is disposable.</summary>
        public async ValueTask DisposeAsync()
        {
            if (this._handler is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }
            else
            {
                (this._handler as IDisposable)?.Dispose();
            }
        }
    }
}