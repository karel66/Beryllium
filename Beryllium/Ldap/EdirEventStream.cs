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
        private Thread? _pumpThread;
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
                () => this._connection.ExtendedOperationAsync(request, null, null, ct),
                this._connection, TimeSpan.FromSeconds(Math.Max(1, this._options.ConnectTimeoutSeconds)), "Monitor Events request", ct, this._time);

            this._logger.LogInformation("Monitoring eDirectory events on {Host}:{Port}: {Types}",
                this._options.Host, this._options.Port, string.Join(", ", eventTypes.Select(t => new EdirEvent(t, 0, 0).TypeName)));

            // GetResponse() blocks, so read on a dedicated thread.
            this._pumpThread = new Thread(() => Pump(queue, writer)) { IsBackground = true, Name = "eDirectory event stream" };
            this._pumpThread.Start();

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
                    LdapMessage message = queue.GetResponse();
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
                            List<(int EventType, int ResultType)> rejected = EdirEvents.DecodeMonitorResponse(final.Value);
                            string detail = rejected.Count == 0
                                ? ""
                                : " Rejected event types: " + string.Join(", ", rejected.Select(r => new EdirEvent(r.EventType, r.ResultType, 0).TypeName)) + ".";
                            throw new LdapException(
                                $"eDirectory ended the event stream (result {final.ResultCode}: {final.ErrorMessage}).{detail}",
                                final.ResultCode, final.ErrorMessage);

                        case LdapResponse response when response.ResultCode != LdapException.Success:
                            throw new LdapException(response.ErrorMessage, response.ResultCode, response.ErrorMessage);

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
                    _ = await LdapWait.LimitAsync(_ => connection.ReadAsync("", ["vendorVersion"], ct), limit, this._time, timeout, late =>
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
                try { this._connection?.Disconnect(); } catch { /* already broken */ }
            }
        }

        private static IOException KeepAliveFailed(Exception ex) => new("eDirectory event connection keep-alive failed.", ex);

        public async ValueTask DisposeAsync()
        {
            this._cts.Cancel();
            try { this._connection?.Disconnect(); } catch { /* ignore */ }
            if (this._keepAlive is not null)
            {
                await this._keepAlive;
            }

            _ = (this._pumpThread?.Join(TimeSpan.FromSeconds(5)));
            this._connection?.Dispose();
            this._cts.Dispose();
        }
    }
}