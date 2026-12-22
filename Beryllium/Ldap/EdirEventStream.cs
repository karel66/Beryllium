using System.Threading.Channels;

using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Ldap
{
    /// <summary>
    /// One eDirectory LDAP Event Services subscription on its own connection. The extended operation
    /// produces a stream of intermediate responses, read here on a dedicated thread. Events go to a
    /// channel; the channel completes with an exception when the stream fails or the server ends it.
    /// </summary>
    public sealed class EdirEventStream(BerylliumOptions options, LdapConnectionFactory connectionFactory, ILogger logger,
        TimeProvider? time = null) : IAsyncDisposable
    {
        private readonly BerylliumOptions _options = options;
        private readonly LdapConnectionFactory _connectionFactory = connectionFactory;
        private readonly ILogger _logger = logger;
        private readonly TimeProvider _time = time ?? TimeProvider.System;
        private readonly CancellationTokenSource _cts = new();
        private LdapConnection? _connection;
        private readonly TaskCompletionSource _pumpEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _pumping;
        private int _disposed;
        private Task? _keepAlive;

        /// <summary>Connects, binds and registers for events. Returns once the server accepted the request.</summary>
        public async Task StartAsync(ChannelWriter<EdirEvent> writer, CancellationToken ct)
        {
            this._connection = await this._connectionFactory.CreateBoundConnectionAsync(ct);

            int[] eventTypes = [.. this._options.EffectiveEventTypes.Select(t => (int)t).Distinct()];
            LdapExtendedOperation request = new(
                EdirEvents.MonitorEventsRequestOid,
                EdirEvents.EncodeMonitorRequest(eventTypes, EdirEventResultType.Success));

            LdapResponseQueue queue = await LdapConnectionFactory.Limited(
                token => this._connection.ExtendedOperationAsync(request, null, null, token),
                this._connection, TimeSpan.FromSeconds(Math.Max(1, this._options.ConnectTimeoutSeconds)), "Monitor Events request", ct, this._time);

            this._logger.LogInformation("Monitoring eDirectory events on {Host}:{Port}: {Types}",
                this._options.Host, this._options.Port, string.Join(", ", eventTypes.Select(EdirEvent.FormatTypeName)));

            // GetResponse() blocks, so read on a dedicated thread.
            new Thread(() => Pump(queue, writer)) { IsBackground = true, Name = "eDirectory event stream" }.Start();
            this._pumping = true;

            if (this._options.KeepAliveSeconds > 0)
            {
                this._keepAlive = KeepAliveAsync(writer, this._cts.Token);
            }
        }

        private void Pump(LdapResponseQueue queue, ChannelWriter<EdirEvent> writer)
        {
            try
            {
                while (!this._cts.IsCancellationRequested)
                {
                    LdapMessage? message = queue.GetResponse();
                    switch (message)
                    {
                        case LdapIntermediateResponse intermediate when intermediate.GetId() == EdirEvents.EventNotificationOid:
                            byte[] value = intermediate.GetValue() ?? [];
                            try
                            {
                                EdirEvent decoded = EdirEvents.DecodeNotification(value);
                                if (decoded.Entry is null && decoded.DataType != EdirEventDataType.None && this._logger.IsEnabled(LogLevel.Debug))
                                {
                                    this._logger.LogDebug("Event not decoded: {Raw}", EdirEvents.DescribeRaw(value, 1024));
                                }

                                _ = writer.TryWrite(decoded);
                            }
                            catch (FormatException ex)
                            {
                                this._logger.LogWarning("Skipping an event notification that could not be decoded: {Error} ({Raw})",
                                    ex.Message, EdirEvents.DescribeRaw(value, 512));
                            }
                            break;

                        case LdapIntermediateResponse other:
                            this._logger.LogDebug("Ignoring intermediate response {Oid}", other.GetId());
                            break;

                        case LdapExtendedResponse final:
                            // An extended response always ends the operation: the stream is over.
                            throw StreamEnded(final.Id, final.Value, final.ResultCode, final.ErrorMessage);

                        case LdapResponse response when response.ResultCode != LdapException.Success:
                            throw new LdapException(response.ErrorMessage, response.ResultCode, response.ErrorMessage);

                        case null:
                            throw new IOException("The eDirectory event connection was closed.");

                        default:
                            this._logger.LogDebug("Ignoring LDAP message type {Type}", message.Type);
                            break;
                    }
                }
                _ = writer.TryComplete();
            }
            catch (Exception ex)
            {
                _ = writer.TryComplete(this._cts.IsCancellationRequested ? null : ex);
            }
            finally
            {
                _ = this._pumpEnded.TrySetResult();
            }
        }

        /// <summary>
        /// The error for an extended response that ends the stream. Only a Monitor Events response lists the event types it
        /// rejected; any other (a notice of disconnection), or one that does not decode, still gives its result and message.
        /// </summary>
        internal static LdapException StreamEnded(string? oid, byte[]? value, int resultCode, string? message)
        {
            string detail = "";
            if (oid == EdirEvents.MonitorEventsResponseOid)
            {
                try
                {
                    List<(int EventType, int ResultType)> rejected = EdirEvents.DecodeMonitorResponse(value);
                    if (rejected.Count > 0)
                    {
                        detail = " Rejected event types: " + string.Join(", ", rejected.Select(r => EdirEvent.FormatTypeName(r.EventType))) + ".";
                    }
                }
                catch (FormatException ex)
                {
                    detail = $" Its list of rejected event types could not be decoded: {ex.Message}";
                }
            }
            return new LdapException($"eDirectory ended the event stream (result {resultCode}: {message}).{detail}", resultCode, message);
        }

        /// <summary>Reads the root DSE now and then, so a dead connection is noticed and idle firewalls keep it open.</summary>
        private async Task KeepAliveAsync(ChannelWriter<EdirEvent> writer, CancellationToken ct)
        {
            using PeriodicTimer timer = new(TimeSpan.FromSeconds(this._options.KeepAliveSeconds), this._time);
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    // Novell waits for the answer synchronously and ignores the token meanwhile, so only the time limit can
                    // end the wait, by dropping the connection. The stream is ended with the keep-alive's error first: the
                    // reader thread sees the dropped connection at once and would otherwise end it with a bare "Connect
                    // Error", hiding why.
                    LdapConnection connection = this._connection!;
                    TimeSpan limit = TimeSpan.FromSeconds(Math.Max(10, this._options.ConnectTimeoutSeconds));
                    string timeout = $"No answer to the keep-alive read within {limit.TotalSeconds:0} s.";
                    _ = await LdapWait.LimitAsync(token => connection.ReadAsync("", ["vendorVersion"], token), limit, this._time, timeout, late =>
                    {
                        if (!ct.IsCancellationRequested)
                        {
                            _ = writer.TryComplete(KeepAliveFailed(new LdapException(timeout, LdapException.LdapTimeout, timeout)));
                        }
                        LdapConnectionFactory.Drop(connection);
                    }, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                this._logger.LogWarning(ex, "Event stream keep-alive failed");
                _ = writer.TryComplete(KeepAliveFailed(ex));
                if (this._connection is { } failed)
                {
                    // Not here: after a timeout the read may still hold the lock that closing needs, and DisposeAsync waits for this task.
                    LdapConnectionFactory.Drop(failed);
                }
            }
        }

        private static IOException KeepAliveFailed(Exception ex) => new("eDirectory event connection keep-alive failed.", ex);

        /// <summary>
        /// Ends the stream and waits for its reader thread, for at most 5 s. The connection is closed on the thread pool,
        /// without waiting: after a timeout, a request still under way may hold the lock that closing needs.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref this._disposed, 1) == 1)
            {
                return;
            }

            await this._cts.CancelAsync();
            if (this._connection is { } connection)
            {
                LdapConnectionFactory.Drop(connection);
            }
            if (this._keepAlive is not null)
            {
                await this._keepAlive;
            }

            if (this._pumping)
            {
                try
                {
                    await this._pumpEnded.Task.WaitAsync(TimeSpan.FromSeconds(5), this._time);
                }
                catch (TimeoutException)
                {
                    this._logger.LogWarning("The event stream's reader did not stop within 5 s of closing its connection");
                }
            }

            if (this._connection is { } closing)
            {
                _ = Task.Run(() =>
                {
                    try { closing.Dispose(); } catch { /* already broken */ }
                }, CancellationToken.None);
            }
            this._cts.Dispose();
        }
    }
}