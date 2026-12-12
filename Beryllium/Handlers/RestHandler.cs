using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Beryllium.Http;
using Beryllium.Monitoring;
using Beryllium.Options;

namespace Beryllium.Handlers;

/// <summary>
/// Handler of every filter: logs each change, then sends it as JSON
/// (<see cref="RestEventPayload"/>) with an HTTP POST to that URL, with the filter's <see cref="MonitoredSearch.Account"/>.
/// <list type="bullet">
/// <item>Any 2xx answer: done.</item>
/// <item>No answer, a timeout, 408, 429 or 5xx: tried again, waiting 1 second, then twice as long each time up to
/// <see cref="RestOptions.MaxRetryDelaySeconds"/> (or as long as the server's Retry-After says), for as long as it
/// takes. The filter's later events wait meanwhile, so the order is kept; they are kept in the pending-events folder.</item>
/// <item>Any other answer (400, 401, 404, ...): logged as an error with the start of the answer, and the event is dropped,
/// so one event the receiver refuses cannot stop the filter.</item>
/// </list>
/// Each attempt carries "Authorization: TOTP &lt;code&gt;" (<see cref="Totp"/>, from <see cref="RestOptions.Seed"/>), made
/// just before it is sent, since a code is valid for one second only. A receiver that refuses the code with 401 makes
/// the event dropped like any other refusal.
/// When the service stops (or the filter's session restarts) during the wait, the event stays pending and is sent again
/// later, so the receiver may get an event twice; the <c>X-Beryllium-Delivery-Id</c> header (and <c>deliveryId</c> in the
/// body) lets it recognise repeats. The eDirectory <c>eventId</c> is not unique and must not be used for that.
/// </summary>
public sealed class RestHandler : LoggingFilterHandler
{
    /// <summary>Name of the HttpClient (IHttpClientFactory) the handler posts with.</summary>
    public const string HttpClientName = "Beryllium.Rest";

    /// <summary>Scheme of the Authorization header, as Rubidium sends it.</summary>
    public const string AuthorizationScheme = "TOTP";

    /// <summary>Header with the change's <see cref="DirectoryChangeEvent.DeliveryId"/>, the same on every attempt and replay.</summary>
    public const string DeliveryIdHeader = "X-Beryllium-Delivery-Id";

    /// <summary>
    /// Header with the eDirectory timestamp (<see cref="DirectoryChangeEvent.EventId"/>), when it has one. Kept for
    /// receivers written before <see cref="DeliveryIdHeader"/>; it is not unique, so it must not be used to recognise repeats.
    /// </summary>
    public const string EventIdHeader = "X-Beryllium-Event-Id";

    private const int MaxLoggedBodyLength = 500;

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly MonitoredSearch _filter;
    private readonly Uri _url;
    private readonly IHttpClientFactory _clients;
    private readonly Totp _totp;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _maxDelay;

    public RestHandler(MonitoredSearch filter, IHttpClientFactory clients, Totp totp, BerylliumOptions options, ILogger<RestHandler> logger)
        : base(logger)
    {
        if (MonitoredSearch.UrlProblem(filter.Url) is { } problem)
            throw new InvalidOperationException($"Filter \"{filter.Name}\": {problem}");
        _filter = filter;
        _url = new Uri(filter.Url!.Trim());
        _clients = clients;
        _totp = totp;
        _timeout = TimeSpan.FromSeconds(Math.Max(1, options.Rest.TimeoutSeconds));
        _maxDelay = TimeSpan.FromSeconds(Math.Max(1, options.Rest.MaxRetryDelaySeconds));
    }

    /// <summary>Waits between attempts; the tests replace it so they need not wait.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public override async Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
    {
        await base.HandleAsync(change, cancellationToken);

        var payload = RestEventPayload.From(change, _filter.ServiceAccountDn);
        var delay = TimeSpan.FromSeconds(1);
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan? retryAfter = null;
            string failure;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_timeout);
                using var request = new HttpRequestMessage(HttpMethod.Post, _url)
                {
                    Content = JsonContent.Create(payload, options: JsonOptions),
                };
                request.Headers.Authorization = new AuthenticationHeaderValue(AuthorizationScheme, _totp.Current());
                request.Headers.TryAddWithoutValidation(DeliveryIdHeader, change.DeliveryId.ToString());
                if (change.EventId is { } eventId)
                    request.Headers.TryAddWithoutValidation(EventIdHeader, eventId);

                using var response = await _clients.CreateClient(HttpClientName).SendAsync(request, timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    if (attempt > 1)
                        Logger.LogInformation("[{Filter}] Sent {ChangeType} {Dn} to {Url} on attempt {Attempt}",
                            _filter.Name, change.ChangeType, change.Dn, _url, attempt);
                    return;
                }

                string body = await ReadStartAsync(response, cancellationToken);
                if (!IsTransient(response.StatusCode))
                {
                    Logger.LogError("[{Filter}] {Url} refused {ChangeType} {Dn} ({EventId}) with {Status} {Reason}: {Body}. The event is dropped.{Hint}",
                        _filter.Name, _url, change.ChangeType, change.Dn, change.EventId, (int)response.StatusCode, response.ReasonPhrase, body,
                        response.StatusCode == HttpStatusCode.Unauthorized
                            ? " Check that the receiver has the same Rest:Seed and that both clocks are right (a code is valid for one second)."
                            : "");
                    return;
                }
                retryAfter = RetryAfter(response);
                failure = $"{(int)response.StatusCode} {response.ReasonPhrase}: {body}";
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                failure = $"no answer within {_timeout.TotalSeconds:0} seconds";
            }
            catch (HttpRequestException ex)
            {
                failure = ex.Message;
            }

            var wait = retryAfter is { } ra ? TimeSpan.FromTicks(Math.Clamp(ra.Ticks, delay.Ticks, _maxDelay.Ticks)) : delay;
            Logger.Log(attempt == 1 ? LogLevel.Warning : LogLevel.Error,
                "[{Filter}] Sending {ChangeType} {Dn} to {Url} failed (attempt {Attempt}): {Failure}. Trying again in {Wait}.",
                _filter.Name, change.ChangeType, change.Dn, _url, attempt, failure, wait);
            await Delay(wait, cancellationToken);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _maxDelay.Ticks));
        }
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

    private static async Task<string> ReadStartAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            string body = await response.Content.ReadAsStringAsync(ct);
            return body.Length > MaxLoggedBodyLength ? body[..MaxLoggedBodyLength] + "…" : body;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return "(answer could not be read)";
        }
    }
}

/// <summary>
/// The JSON body <see cref="RestHandler"/> posts: the change (see <see cref="DirectoryChangeEvent"/> for the fields) with
/// the name of its filter and the filter's <see cref="MonitoredSearch.Account"/>. Property names are camelCase, enums are
/// strings and times ISO 8601. Changing a field here changes what receivers get.
/// </summary>
public sealed record RestEventPayload(
    string Filter,
    string? Account,
    Guid DeliveryId,
    DirectoryChangeType ChangeType,
    string EventType,
    string Dn,
    string? PreviousDn,
    IReadOnlyList<AttributeChange> AttributeChanges,
    string? Perpetrator,
    string? ObjectClass,
    string? Syntax,
    string? EventId,
    DateTimeOffset? EventTime,
    DateTimeOffset ChangeTime,
    DateTimeOffset DetectedAt,
    bool Replayed)
{
    public static RestEventPayload From(DirectoryChangeEvent change, string? account) => new(
        change.SearchName, account, change.DeliveryId, change.ChangeType, change.EventType, change.Dn, change.PreviousDn,
        change.AttributeChanges, change.Perpetrator, change.ObjectClass, change.Syntax, change.EventId,
        change.EventTime, change.ChangeTime, change.DetectedAt, change.Replayed);
}
