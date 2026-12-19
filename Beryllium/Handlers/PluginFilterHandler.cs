using System.Diagnostics;
using System.Text;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Delivers a filter's changes to its handler (the <see cref="IDirectoryChangeHandler"/> of its assembly): logs each
    /// change, then calls the handler.
    /// <list type="bullet">
    /// <item>It returns: delivered. LDIF change records it returned are written back to eDirectory as the WriterAccount
    /// (<see cref="WriteBack"/>, see <see cref="WriteBackAsync"/>).</item>
    /// <item>It throws <see cref="TransientHandlerException"/>: tried again, waiting 1 second, then twice as long each
    /// time up to <see cref="HandlersOptions.MaxRetryDelaySeconds"/> (or at least the exception's
    /// <see cref="TransientHandlerException.RetryAfter"/>), randomized by ±25 %, for as long as it takes. The filter's
    /// later events wait meanwhile, so the order is kept; they are kept in the pending-events store. One instance serves
    /// all workers of a filter, and the wait holds them all (<see cref="ReceiverGate"/>): when it is over, one worker
    /// tries its event as a probe and the others go on once it gets through.</item>
    /// <item>It throws anything else: logged as an error, and the event is dropped, so one event the handler cannot take
    /// does not stop the filter.</item>
    /// </list>
    /// When the service stops during a call or a wait, the event stays pending and is handed over again later, so a
    /// handler may get an event twice; <see cref="DirectoryChangeEvent.DeliveryId"/> lets it recognise repeats.
    /// </summary>
    public sealed class PluginFilterHandler : IFilterHandler, IAsyncDisposable
    {
        private const int MaxValueLength = 200;

        private readonly MonitoredSearch _filter;
        private readonly IDirectoryChangeHandler _handler;
        private readonly ILogger _logger;
        private readonly BerylliumMetrics? _metrics;
        private readonly ReceiverGate _gate;
        private readonly WriteBack? _writeBack;

        public PluginFilterHandler(MonitoredSearch filter, IDirectoryChangeHandler handler, BerylliumOptions options,
            ILogger<PluginFilterHandler> logger, BerylliumMetrics? metrics = null, LdapConnectionPool? pool = null)
        {
            this._filter = filter;
            this._handler = handler;
            this._logger = logger;
            this._metrics = metrics;
            TimeSpan maxDelay = TimeSpan.FromSeconds(Math.Max(1, options.Handlers.MaxRetryDelaySeconds));
            this._gate = new ReceiverGate(maxDelay);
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
        internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

        /// <summary>The filter's circuit breaker, shared by its workers (tests set its clock and randomness).</summary>
        internal ReceiverGate Gate => this._gate;

        public async Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            this._logger.LogInformation(
                "[{Search}] {ChangeType} ({EventType}) {Dn}{PreviousDn}{Details} by {Perpetrator} at {ChangeTime:u} (event {EventId})",
                change.SearchName,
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
                ReceiverGate.Pass pass = await this._gate.EnterAsync(this.Delay, cancellationToken);
                if (attempt > 1)
                {
                    this._metrics?.Retrying(this._filter.Name); // after the wait: a stop during it means no retry
                }
                if (pass.IsProbe)
                {
                    this._logger.LogDebug("[{Filter}] Probing the handler with {ChangeType} {Dn}", this._filter.Name, change.ChangeType, change.Dn);
                }

                string? script;
                TransientHandlerException? transient = null;
                bool judged = false; // the call told whether the handler works (or not: transient)
                long startedAt = Stopwatch.GetTimestamp();
                try
                {
                    script = await this._handler.HandleAsync(change, cancellationToken);
                    judged = true;
                    this._metrics?.HandlerEnded(this._filter.Name, "success", Stopwatch.GetElapsedTime(startedAt));
                    this._metrics?.Delivered(this._filter.Name, change.DetectedAt);
                    if (this._gate.Succeeded())
                    {
                        this._logger.LogInformation("[{Filter}] The handler works again; the filter's workers go on", this._filter.Name);
                    }
                    if (attempt > 1)
                    {
                        this._logger.LogInformation("[{Filter}] Handled {ChangeType} {Dn} on attempt {Attempt}",
                            this._filter.Name, change.ChangeType, change.Dn, attempt);
                    }
                }
                catch (TransientHandlerException ex)
                {
                    judged = true;
                    this._metrics?.HandlerEnded(this._filter.Name, "retry", Stopwatch.GetElapsedTime(startedAt));
                    transient = ex;
                    script = null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // The handler works, it just cannot take this event: like a refusal, it closes the gate.
                    judged = true;
                    this._metrics?.HandlerEnded(this._filter.Name, "failed", Stopwatch.GetElapsedTime(startedAt));
                    this._metrics?.Dropped(this._filter.Name);
                    if (this._gate.Succeeded())
                    {
                        this._logger.LogInformation("[{Filter}] The handler answers again; the filter's workers go on", this._filter.Name);
                    }
                    this._logger.LogError(ex, "[{Filter}] The handler failed for {ChangeType} {Dn} ({EventId}). The event is dropped.",
                        this._filter.Name, change.ChangeType, change.Dn, change.EventId);
                    return;
                }
                finally
                {
                    // Stopped before the call could be judged: a probe hands over to another worker.
                    if (!judged)
                    {
                        this._gate.Abandoned(pass);
                    }
                }

                if (transient is null)
                {
                    // Outside the call: nothing that happens while writing back (waiting for eDirectory, a stop) can be
                    // taken for a failed call and hand the event over again.
                    await this.WriteBackAsync(change, script, cancellationToken);
                    return;
                }

                TimeSpan wait = this._gate.Failed(pass, transient.RetryAfter);
                this._logger.Log(attempt == 1 ? LogLevel.Warning : LogLevel.Error,
                    "[{Filter}] The handler could not take {ChangeType} {Dn} for now (attempt {Attempt}): {Failure}. Trying again in {Wait}.",
                    this._filter.Name, change.ChangeType, change.Dn, attempt, transient.Message, wait);
            }
        }

        /// <summary>
        /// Writes back the LDIF records the handler returned. Nothing happens for null or a script of only blank lines,
        /// comments and <c>version: 1</c>. Records are applied only when the WriterAccount has a password and the whole
        /// script parses (<see cref="LdifParser"/>); otherwise none is, and the error says why (the event itself is
        /// delivered either way).
        /// </summary>
        private async Task WriteBackAsync(DirectoryChangeEvent change, string? script, CancellationToken cancellationToken)
        {
            if (script is null)
            {
                return;
            }

            string text = script.TrimStart('\uFEFF');
            if (!LdifParser.HasRecords(text))
            {
                return;
            }

            if (this._writeBack is null)
            {
                this.Refuse(change, "no-password", $"no {BerylliumOptions.SectionName}:WriterAccount with a Password is set to write with; " +
                    "set its User and a Password from Beryllium.exe --protect");
                return;
            }

            IReadOnlyList<LdifRecord> records;
            try
            {
                records = LdifParser.Parse(text);
            }
            catch (LdifFormatException ex)
            {
                this.Refuse(change, "invalid-ldif", ex.Message);
                return;
            }
            try
            {
                await this._writeBack.ApplyAsync(this._filter, change, records, this.Delay, cancellationToken);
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
            this._logger.LogError("[{Filter}] The handler returned LDIF records for {ChangeType} {Dn} ({DeliveryId}) that are not applied: {Why}. Nothing was written.",
                this._filter.Name, change.ChangeType, change.Dn, change.DeliveryId, why);
        }

        internal static string Describe(IReadOnlyList<AttributeChange> changes)
        {
            StringBuilder details = new();
            foreach (AttributeChange attr in changes)
            {
                details.Append(' ').Append(attr.Attribute).Append(' ').Append(attr.Kind);
                if (attr.AddedValues.Count > 0)
                {
                    details.Append(" +").Append(Join(attr.AddedValues));
                }
                if (attr.RemovedValues.Count > 0)
                {
                    details.Append(" -").Append(Join(attr.RemovedValues));
                }
                if (attr.Kind == AttributeChangeKind.Removed && attr.RemovedValues.Count == 0)
                {
                    details.Append(" (all values)");
                }
            }
            return details.ToString();
        }

        private static string Join(IReadOnlyList<string> values) =>
            "[" + string.Join(", ", values.Select(v => v.Length > MaxValueLength ? v[..MaxValueLength] + "…" : v)) + "]";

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