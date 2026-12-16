using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Http;
using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Handlers;

/// <summary>
/// Handler of every filter: logs each change, then sends it as JSON
/// (<see cref="RestEventPayload"/>) with an HTTP POST to that URL, with the filter's <see cref="MonitoredSearch.Account"/>.
/// <list type="bullet">
/// <item>Any 2xx answer: delivered. An answer with LDIF change records is written back to eDirectory as the filter's
/// account (<see cref="WriteBack"/>), when it is signed like the request (see <see cref="WriteBackAsync"/>).</item>
/// <item>No answer, a timeout, 408, 429 or 5xx: tried again, waiting 1 second, then twice as long each time up to
/// <see cref="RestOptions.MaxRetryDelaySeconds"/> (or as long as the server's Retry-After says), randomized by ±25 %,
/// for as long as it takes. The filter's later events wait meanwhile, so the order is kept; they are kept in the
/// pending-events folder. One handler serves all workers of a filter, and the wait holds them all
/// (<see cref="ReceiverGate"/>): when it is over, one worker sends a probe and the others go on once it gets through.</item>
/// <item>Any other answer (400, 401, 404, ...): logged as an error with the start of the answer, and the event is dropped,
/// so one event the receiver refuses cannot stop the filter.</item>
/// </list>
/// Each attempt carries <c>X-Beryllium-Timestamp</c> and <c>X-Beryllium-Signature</c> (<see cref="RequestSigner"/>, keyed
/// with <see cref="RestOptions.Seed"/>), made just before it is sent over the exact body bytes, so a retry is signed with
/// a new timestamp. A receiver that refuses the signature with 401 makes the event dropped like any other refusal.
/// When the service stops (or the filter's session restarts) during the wait, the event stays pending and is sent again
/// later, so the receiver may get an event twice; the <c>X-Beryllium-Delivery-Id</c> header (and <c>deliveryId</c> in the
/// body) lets it recognise repeats.
/// </summary>
public sealed class RestHandler : LoggingFilterHandler
{
    /// <summary>Name of the HttpClient (IHttpClientFactory) the handler posts with.</summary>
    public const string HttpClientName = "Beryllium.Rest";

    /// <summary>Header with the change's <see cref="DirectoryChangeEvent.DeliveryId"/>, the same on every attempt and replay.</summary>
    public const string DeliveryIdHeader = BerylliumSignature.DeliveryIdHeader;

    private const int MaxLoggedBodyLength = 500;

    /// <summary>Largest answer read for write-back (1 MB); a larger one is refused.</summary>
    internal const int MaxAnswerBytes = 1 << 20;

    /// <summary>Content types an answer with LDIF records may have.</summary>
    internal static readonly HashSet<string> LdifMediaTypes = new(["text/plain", "application/ldif", "text/x-ldif"], StringComparer.OrdinalIgnoreCase);

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly MonitoredSearch _filter;
    private readonly Uri _url;
    private readonly IHttpClientFactory _clients;
    private readonly RequestSigner _signer;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _maxDelay;
    private readonly BerylliumMetrics? _metrics;
    private readonly ReceiverGate _gate;
    private readonly WriteBack? _writeBack;

    public RestHandler(MonitoredSearch filter, IHttpClientFactory clients, RequestSigner signer, BerylliumOptions options, ILogger<RestHandler> logger,
        BerylliumMetrics? metrics = null, LdapConnectionPool? pool = null)
        : base(logger)
    {
        if (MonitoredSearch.UrlProblem(filter.Url) is { } problem)
        {
            throw new InvalidOperationException($"Filter \"{filter.Name}\": {problem}");
        }

        _filter = filter;
        _url = new Uri(filter.Url!.Trim());
        _clients = clients;
        _signer = signer;
        _metrics = metrics;
        _timeout = TimeSpan.FromSeconds(Math.Max(1, options.Rest.TimeoutSeconds));
        _maxDelay = TimeSpan.FromSeconds(Math.Max(1, options.Rest.MaxRetryDelaySeconds));
        _gate = new ReceiverGate(_maxDelay);
        if (pool is not null && filter.CanWriteBack && pool.HasAccount(filter.ServiceAccountDn!))
        {
            _writeBack = new WriteBack(pool, logger, metrics, _maxDelay);
        }
    }

    /// <summary>The filter's write-back, or null when its account has no password (tests set its randomness).</summary>
    internal WriteBack? WriteBack => _writeBack;

    /// <summary>Waits between attempts; the tests replace it so they need not wait.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    /// <summary>The filter's circuit breaker, shared by its workers (tests set its clock and randomness).</summary>
    internal ReceiverGate Gate => _gate;

    public override async Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
    {
        await base.HandleAsync(change, cancellationToken);

        // Serialized once: the signature covers these exact bytes, and every attempt sends the same body.
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(RestEventPayload.From(change, _filter.ServiceAccountDn), JsonOptions);
        string deliveryId = change.DeliveryId.ToString("D");
        for (int attempt = 1; ; attempt++)
        {
            var pass = await _gate.EnterAsync(Delay, cancellationToken);
            if (attempt > 1)
            {
                _metrics?.Retrying(_filter.Name); // after the wait: a stop during it means no retry
            }

            if (pass.IsProbe)
            {
                Logger.LogDebug("[{Filter}] Probing {Url} with {ChangeType} {Dn}", _filter.Name, _url, change.ChangeType, change.Dn);
            }

            TimeSpan? retryAfter = null;
            string failure;
            Answer? delivered = null; // set once the receiver has the event; write-back runs outside the attempt
            bool judged = false; // the answer told whether the receiver is up (or down: transient)
            long startedAt = Stopwatch.GetTimestamp();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_timeout);
                var content = new ByteArrayContent(body);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                using var request = new HttpRequestMessage(HttpMethod.Post, _url) { Content = content };
                var (timestamp, signature) = _signer.Sign(change.DeliveryId, body);
                request.Headers.TryAddWithoutValidation(DeliveryIdHeader, deliveryId);
                request.Headers.TryAddWithoutValidation(RequestSigner.TimestampHeader, timestamp);
                request.Headers.TryAddWithoutValidation(RequestSigner.SignatureHeader, signature);

                using var response = await _clients.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                int status = (int)response.StatusCode;
                if (!IsTransient(response.StatusCode))
                {
                    judged = true;
                    if (_gate.Succeeded())
                    {
                        Logger.LogInformation("[{Filter}] {Url} answers again with {Status}; the filter's workers go on",
                            _filter.Name, _url, status);
                    }
                }
                if (response.IsSuccessStatusCode)
                {
                    // Read within the attempt's time; a failure to read it is a failed attempt like no answer.
                    Answer reply = await ReadAnswerAsync(response, timeout.Token);
                    _metrics?.RequestEnded(_filter.Name, "success", status, Stopwatch.GetElapsedTime(startedAt));
                    _metrics?.Delivered(_filter.Name, change.DetectedAt);
                    if (attempt > 1)
                    {
                        Logger.LogInformation("[{Filter}] Sent {ChangeType} {Dn} to {Url} on attempt {Attempt}",
                            _filter.Name, change.ChangeType, change.Dn, _url, attempt);
                    }

                    delivered = reply;
                    failure = "";
                }
                else
                {

                    // Measured up to the answer's headers, like a success; reading the error body for the log is not part of it.
                    _metrics?.RequestEnded(_filter.Name, IsTransient(response.StatusCode) ? "retry" : "refused", status, Stopwatch.GetElapsedTime(startedAt));
                    string answer = await ReadStartAsync(response, timeout.Token, cancellationToken);
                    if (!IsTransient(response.StatusCode))
                    {
                        _metrics?.Dropped(_filter.Name, status);
                        Logger.LogError("[{Filter}] {Url} refused {ChangeType} {Dn} ({EventId}) with {Status} {Reason}: {Body}. The event is dropped.{Hint}",
                            _filter.Name, _url, change.ChangeType, change.Dn, change.EventId, (int)response.StatusCode, response.ReasonPhrase, answer,
                            RefusalHint(response));
                        return;
                    }
                    retryAfter = RetryAfter(response);
                    judged = true;
                    failure = $"{(int)response.StatusCode} {response.ReasonPhrase}: {answer}";
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _metrics?.RequestEnded(_filter.Name, "timeout", null, Stopwatch.GetElapsedTime(startedAt));
                judged = true;
                failure = $"no answer within {_timeout.TotalSeconds:0} seconds";
            }
            catch (HttpRequestException ex)
            {
                _metrics?.RequestEnded(_filter.Name, "error", null, Stopwatch.GetElapsedTime(startedAt));
                judged = true;
                failure = ex.Message;
            }
            finally
            {
                // Stopped, or an unexpected error, before the answer could be judged: a probe hands over to another worker.
                if (!judged)
                {
                    _gate.Abandoned(pass);
                }
            }

            if (delivered is not null)
            {
                // Outside the attempt: the POST's timeout and error handling are over, so nothing that happens while
                // writing back (waiting for eDirectory, a stop) can be taken for "no answer" and post the event again.
                await WriteBackAsync(change, delivered, cancellationToken);
                return;
            }

            var wait = _gate.Failed(pass, retryAfter);
            Logger.Log(attempt == 1 ? LogLevel.Warning : LogLevel.Error,
                "[{Filter}] Sending {ChangeType} {Dn} to {Url} failed (attempt {Attempt}): {Failure}. Trying again in {Wait}.",
                _filter.Name, change.ChangeType, change.Dn, _url, attempt, failure, wait);
        }
    }

    /// <summary>A 2xx answer as write-back needs it: the raw body (or that it was too large) and the headers it is checked with.</summary>
    private sealed record Answer(int Status, byte[] Body, bool TooLarge, string? MediaType, string? Timestamp, string? Signature);

    private static async Task<Answer> ReadAnswerAsync(HttpResponseMessage response, CancellationToken timeoutToken)
    {
        string? Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
        int status = (int)response.StatusCode;
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (response.Content.Headers.ContentLength > MaxAnswerBytes)
        {
            return new Answer(status, [], true, mediaType, null, null);
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timeoutToken);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeoutToken)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxAnswerBytes)
                {
                    return new Answer(status, [], true, mediaType, null, null);
                }
            }
            return new Answer(status, buffer.ToArray(), false, mediaType,
                Header(BerylliumSignature.TimestampHeader), Header(BerylliumSignature.SignatureHeader));
        }
        catch (IOException ex)
        {
            throw new HttpRequestException($"the answer could not be read: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Writes back the LDIF records of a 2xx answer. Nothing happens for a 204, an empty answer, or one of only blank
    /// lines, comments and <c>version: 1</c>. Records are applied only when all of this holds; otherwise none is, and
    /// the error says why (the event itself is delivered either way):
    /// <list type="bullet">
    /// <item>the answer is at most 1 MB of UTF-8 text with Content-Type <c>text/plain</c>, <c>application/ldif</c> or
    /// <c>text/x-ldif</c>;</item>
    /// <item>it carries <c>X-Beryllium-Timestamp</c> and <c>X-Beryllium-Signature</c>, made like a request's with the
    /// same seed over the answer's raw bytes and the request's delivery id, within 5 minutes of this clock, so only a
    /// holder of the seed can make Beryllium write, and only for this event;</item>
    /// <item>the filter's Account has a password, so there is an account to write as;</item>
    /// <item>the whole script parses (<see cref="LdifParser"/>).</item>
    /// </list>
    /// </summary>
    private async Task WriteBackAsync(DirectoryChangeEvent change, Answer answer, CancellationToken cancellationToken)
    {
        if (answer.Status == (int)HttpStatusCode.NoContent || (answer.Body.Length == 0 && !answer.TooLarge))
        {
            return;
        }

        if (answer.TooLarge)
        {
            Refuse(change, "too-large", $"the answer is larger than {MaxAnswerBytes / (1 << 20)} MB");
            return;
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(answer.Body).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            Refuse(change, "invalid-ldif", "the answer is not UTF-8 text");
            return;
        }
        if (!LdifParser.HasRecords(text))
        {
            return;
        }

        if (answer.MediaType is null || !LdifMediaTypes.Contains(answer.MediaType))
        {
            Refuse(change, "content-type", $"its Content-Type is {answer.MediaType ?? "missing"}, not text/plain, application/ldif or text/x-ldif",
                LogLevel.Warning);
            return;
        }

        var check = _signer.Verify(change.DeliveryId, answer.Timestamp, answer.Signature, answer.Body);
        if (check != SignatureCheck.Ok)
        {
            Refuse(change, check == SignatureCheck.Missing ? "unsigned" : "invalid-signature", check switch
            {
                SignatureCheck.Missing => "it has no X-Beryllium-Timestamp and X-Beryllium-Signature",
                SignatureCheck.Malformed => "its X-Beryllium-Timestamp or X-Beryllium-Signature is malformed",
                SignatureCheck.Skewed => "its X-Beryllium-Timestamp is more than 5 minutes from this server's clock",
                _ => "its signature does not match",
            } + ". The receiver signs the raw answer bytes with the same Rest:Seed and the request's X-Beryllium-Delivery-Id " +
                "(BerylliumSignature.Sign in Beryllium.API); check both, and that the clocks agree");
            return;
        }

        if (_writeBack is null)
        {
            Refuse(change, "no-password", $"the filter's Account has no Password to write with; add one (Beryllium.exe --protect) to " +
                $"{BerylliumOptions.SectionName}:Filters, filter \"{_filter.Name}\"");
            return;
        }

        IReadOnlyList<LdifRecord> records;
        try
        {
            records = LdifParser.Parse(text);
        }
        catch (LdifFormatException ex)
        {
            Refuse(change, "invalid-ldif", ex.Message);
            return;
        }
        try
        {
            await _writeBack.ApplyAsync(_filter, change, records, Delay, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Not an LDAP answer (those are handled per record): a bug or the library. The event was delivered, so it
            // is not posted again; the records not applied by now are lost, and the log says so.
            Logger.LogError(ex, "[{Filter}] Write-back for {ChangeType} {Dn} ({DeliveryId}) failed unexpectedly; records not applied by now are not tried again.",
                _filter.Name, change.ChangeType, change.Dn, change.DeliveryId);
        }
    }

    private void Refuse(DirectoryChangeEvent change, string reason, string why, LogLevel level = LogLevel.Error)
    {
        _metrics?.WriteBackRefused(_filter.Name, reason);
        Logger.Log(level, "[{Filter}] {Url} answered {ChangeType} {Dn} ({DeliveryId}) with LDIF records that are not applied: {Why}. Nothing was written.",
            _filter.Name, _url, change.ChangeType, change.Dn, change.DeliveryId, why);
    }

    /// <summary>Statuses worth trying again: the receiver is busy, down or slow, not refusing the event.</summary>
    internal static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    private static TimeSpan? RetryAfter(HttpResponseMessage response) => response.Headers.RetryAfter switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } => date - DateTimeOffset.UtcNow,
        _ => null,
    };

    private static string RefusalHint(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return " Check that the receiver has the same Rest:Seed, checks the signature over the raw body, and that both clocks agree.";
        }

        if ((int)response.StatusCode is >= 300 and < 400)
        {
            return response.Headers.Location is { } location
                ? $" Redirects are not followed (Location: {location}); set Url to the final endpoint."
                : " Redirects are not followed; set Url to the final endpoint.";
        }

        return "";
    }

    private static async Task<string> ReadStartAsync(HttpResponseMessage response, CancellationToken timeoutToken, CancellationToken callerToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timeoutToken);
            // Up to 4 UTF-8 bytes per character, plus 1 byte to detect truncation without buffering large bodies.
            var buffer = new byte[MaxLoggedBodyLength * 4 + 1];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(total), timeoutToken);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }
            var encoding = GetEncodingOrUtf8(response.Content.Headers.ContentType?.CharSet);
            string body = encoding.GetString(buffer, 0, total);
            if (total == buffer.Length && body.EndsWith('\uFFFD'))
            {
                body = body[..^1];
            }

            return body.Length > MaxLoggedBodyLength || total == buffer.Length
                ? body[..Math.Min(body.Length, MaxLoggedBodyLength)] + "…"
                : body;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return "(answer could not be read)";
        }
    }

    private static System.Text.Encoding GetEncodingOrUtf8(string? charSet)
    {
        if (string.IsNullOrWhiteSpace(charSet))
        {
            return System.Text.Encoding.UTF8;
        }

        try { return System.Text.Encoding.GetEncoding(charSet.Trim('"', ' ')); }
        catch (ArgumentException) { return System.Text.Encoding.UTF8; }
    }
}