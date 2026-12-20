using System.Threading.Channels;

using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Ldap;

/// <summary>
/// One eDirectory LDAP Event Services subscription on its own connection. The extended operation
/// produces a stream of intermediate responses, read here on a dedicated thread. Events go to a
/// channel; the channel completes with an exception when the stream fails or the server ends it.
/// </summary>
public sealed class EdirEventStream : IAsyncDisposable
{
    private readonly BerylliumOptions _options;
    private readonly LdapConnectionFactory _connectionFactory;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private LdapConnection? _connection;
    private Thread? _pumpThread;
    private Task? _keepAlive;

    public EdirEventStream(BerylliumOptions options, LdapConnectionFactory connectionFactory, ILogger logger)
    {
        _options = options;
        _connectionFactory = connectionFactory;
        _logger = logger;
    }

    /// <summary>Connects, binds and registers for events. Returns once the server accepted the request.</summary>
    public async Task StartAsync(ChannelWriter<EdirEvent> writer, CancellationToken ct)
    {
        var o = _options;
        _connection = await _connectionFactory.CreateBoundConnectionAsync(ct);

        var eventTypes = o.EffectiveEventTypes.Select(t => (int)t).Distinct().ToArray();
        var request = new LdapExtendedOperation(
            EdirEvents.MonitorEventsRequestOid,
            EdirEvents.EncodeMonitorRequest(eventTypes, EdirEventResultType.Success));

        LdapResponseQueue queue = await LdapConnectionFactory.Limited(
            () => _connection.ExtendedOperationAsync(request, (LdapConstraints?)null, (LdapResponseQueue?)null, ct),
            _connection, TimeSpan.FromSeconds(Math.Max(1, o.ConnectTimeoutSeconds)), "Monitor Events request", ct);

        _logger.LogInformation("Monitoring eDirectory events on {Host}:{Port}: {Types}",
            o.Host, o.Port, string.Join(", ", eventTypes.Select(t => new EdirEvent(t, 0, 0).TypeName)));

        // GetResponse() blocks, so read on a dedicated thread.
        _pumpThread = new Thread(() => Pump(queue, writer)) { IsBackground = true, Name = "eDirectory event stream" };
        _pumpThread.Start();

        if (o.KeepAliveSeconds > 0)
        {
            _keepAlive = KeepAliveAsync(writer, _cts.Token);
        }
    }

    private void Pump(LdapResponseQueue queue, ChannelWriter<EdirEvent> writer)
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                LdapMessage message = queue.GetResponse();
                switch (message)
                {
                    case LdapIntermediateResponse intermediate when intermediate.GetId() == EdirEvents.EventNotificationOid:
                        byte[] value = intermediate.GetValue() ?? [];
                        try
                        {
                            var decoded = EdirEvents.DecodeNotification(value);
                            if (decoded.Entry is null && decoded.DataType != EdirEventDataType.None && _logger.IsEnabled(LogLevel.Debug))
                            {
                                _logger.LogDebug("Event {Type} with {DataType} data, not decoded. Raw ({Length} bytes): {Hex}",
                                    decoded.TypeName, decoded.DataType, value.Length, Convert.ToHexString(value, 0, Math.Min(value.Length, 1024)));
                            }

                            writer.TryWrite(decoded);
                        }
                        catch (FormatException ex)
                        {
                            _logger.LogWarning("Skipping an event notification that could not be decoded: {Error} Raw ({Length} bytes): {Hex}",
                                ex.Message, value.Length, Convert.ToHexString(value, 0, Math.Min(value.Length, 512)));
                        }
                        break;

                    case LdapIntermediateResponse other:
                        _logger.LogDebug("Ignoring intermediate response {Oid}", other.GetId());
                        break;

                    case LdapExtendedResponse final:
                        // An extended response always ends the operation: the stream is over.
                        var rejected = EdirEvents.DecodeMonitorResponse(final.Value);
                        string detail = rejected.Count == 0
                            ? ""
                            : " Rejected event types: " + string.Join(", ", rejected.Select(r => new EdirEvent(r.EventType, r.ResultType, 0).TypeName)) + ".";
                        throw new LdapException(
                            $"eDirectory ended the event stream (result {final.ResultCode}: {final.ErrorMessage}).{detail}",
                            final.ResultCode, final.ErrorMessage);

                    case LdapResponse response when response.ResultCode != LdapException.Success:
                        throw new LdapException(response.ErrorMessage, response.ResultCode, response.ErrorMessage);

                    default:
                        _logger.LogDebug("Ignoring LDAP message type {Type}", message.Type);
                        break;
                }
            }
            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(_cts.IsCancellationRequested ? null : ex);
        }
    }

    /// <summary>Reads the root DSE now and then, so a dead connection is noticed and idle firewalls keep it open.</summary>
    private async Task KeepAliveAsync(ChannelWriter<EdirEvent> writer, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.KeepAliveSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, _options.ConnectTimeoutSeconds)));
                await _connection!.ReadAsync("", ["vendorVersion"], timeout.Token);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Event stream keep-alive failed");
            writer.TryComplete(new IOException("eDirectory event connection keep-alive failed.", ex));
            try { _connection?.Disconnect(); } catch { /* already broken */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _connection?.Disconnect(); } catch { /* ignore */ }
        if (_keepAlive is not null)
        {
            await _keepAlive;
        }

        _pumpThread?.Join(TimeSpan.FromSeconds(5));
        _connection?.Dispose();
        _cts.Dispose();
    }
}