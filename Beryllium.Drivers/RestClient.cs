using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using Beryllium.API;

namespace Beryllium.Drivers
{
    /// <summary>
    /// The REST calls of one handler, over one <see cref="HttpClient"/> that is made at the first call. Tells apart what is
    /// worth trying again (<see cref="TransientHandlerException"/>) from what would fail each time, and so hold up the driver for good.
    /// </summary>
    /// <param name="create">Makes the client.</param>
    /// <param name="settings">Those the handler was made with, if any.</param>
    internal sealed class RestClient(Func<HttpClient> create, RestSettings? settings = null) : IDisposable
    {
        /// <summary>Property names in camel case, read in any case, as web services have them.</summary>
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private readonly Lock _lock = new();
        private HttpClient? _client;
        private bool _disposed;

        /// <summary>Calls the service and returns what <paramref name="read"/> takes from its answer.</summary>
        public async Task<T> CallAsync<T>(HttpMethod method, string url, object? body, Func<HttpContent, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(method);
            ArgumentNullException.ThrowIfNull(url);
            HttpClient client = Client();
            using HttpRequestMessage request = new(method, Address(url, client.BaseAddress));
            if (settings is { HasCertificates: true } && request.RequestUri is { IsAbsoluteUri: true } address && address.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException($"{Describe(request)} was not sent: the handler has certificates set, which only an https:// address uses.");
            }
            if (body is not null)
            {
                // Bytes rather than JsonContent, which is sent in chunks: not every service takes a body without its length.
                request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, Json));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }

            using HttpResponseMessage response = await SendAsync(client, request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await read(response.Content, cancellationToken);
            }

            string problem = $"{Describe(request)} answered {(int)response.StatusCode} ({response.StatusCode})";
            throw IsTransient(response.StatusCode)
                ? new TransientHandlerException(problem, RetryAfter(response.Headers.RetryAfter))
                : new HttpRequestException(problem, null, response.StatusCode);
        }

        /// <summary>The answer as JSON; the default of <typeparamref name="T"/> when it has no body.</summary>
        public static async Task<T?> ReadJsonAsync<T>(HttpContent content, CancellationToken cancellationToken)
        {
            // Not ReadFromJsonAsync: that is the framework's, which knows only the service's copy of System.Text.Json. A handler that
            // brings its own has another JsonSerializerOptions, for which .NET does not find the method.
            byte[] body = await content.ReadAsByteArrayAsync(cancellationToken);
            Encoding written = EncodingOf(content);
            ReadOnlySpan<byte> json = written.CodePage == Encoding.UTF8.CodePage ? body : Encoding.Convert(written, Encoding.UTF8, body);
            if (json.StartsWith(Encoding.UTF8.Preamble))
            {
                json = json[Encoding.UTF8.Preamble.Length..];
            }
            return json.IsEmpty ? default : JsonSerializer.Deserialize<T>(json, Json);
        }

        /// <summary>
        /// The encoding the answer names, or UTF-8, which JSON is meant to be, when it names none or one that .NET does not
        /// know: some services write "utf8". By now the service has done its work, so a label is no reason to fail.
        /// </summary>
        private static Encoding EncodingOf(HttpContent content)
        {
            try
            {
                return content.Headers.ContentType?.CharSet is { } name ? Encoding.GetEncoding(name.Trim('"')) : Encoding.UTF8;
            }
            catch (ArgumentException)
            {
                return Encoding.UTF8;
            }
        }

        public void Dispose()
        {
            lock (this._lock)
            {
                this._disposed = true;
                this._client?.Dispose();
            }
        }

        /// <summary>
        /// The whole address of a call. With <see cref="RestSettings"/>, a relative url is added to the path of the Target, also
        /// one that starts with "/": .NET would put that in place of the path, and take what follows a "//" for another server.
        /// After such a "/" nothing is taken for a whole address either: an url made of data ("/" and an id) must not reach
        /// another server, with the handler's certificate.
        /// </summary>
        private Uri Address(string url, Uri? baseAddress)
        {
            Uri address = settings is not null && url.StartsWith('/')
                ? new Uri($"./{url.TrimStart('/')}", UriKind.Relative) // "./", or .NET refuses a ':' in the first part
                : new Uri(url, UriKind.RelativeOrAbsolute);
            return address.IsAbsoluteUri || baseAddress is null ? address : new Uri(baseAddress, address);
        }

        private HttpClient Client()
        {
            lock (this._lock)
            {
                ObjectDisposedException.ThrowIf(this._disposed, this);
                return this._client ??= create();
            }
        }

        private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return await client.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError is not (HttpRequestError.ConfigurationLimitExceeded or HttpRequestError.InvalidResponse))
            {
                throw new TransientHandlerException($"{Describe(request)} failed: {Reason(ex)}", null, ex);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TransientHandlerException($"{Describe(request)} got no answer within {client.Timeout.TotalSeconds:0.#} s", null, ex);
            }
        }

        /// <summary>The message, and the innermost one when it has more: for TLS, .NET's own says only that there is an inner exception.</summary>
        private static string Reason(HttpRequestException ex)
        {
            string cause = ex.GetBaseException().Message;
            return ex.Message.Contains(cause, StringComparison.Ordinal) ? ex.Message : $"{ex.Message} {cause}";
        }

        /// <summary>
        /// Whether the service, or a proxy before it, says that it cannot take the request now. Not 500: a service gives it
        /// for a request it always fails on too, and a retry goes on until it succeeds, with the driver's other events waiting.
        /// </summary>
        private static bool IsTransient(HttpStatusCode status)
        {
            return status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
        }

        private static TimeSpan? RetryAfter(RetryConditionHeaderValue? header)
        {
            if (header?.Date is not { } date)
            {
                return header?.Delta;
            }
            TimeSpan wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        /// <summary>The method and address for messages, which are logged: without user name, password and query, which may hold secrets.</summary>
        private static string Describe(HttpRequestMessage request)
        {
            string? address = request.RequestUri is { IsAbsoluteUri: true } uri
                ? uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
                : null;
            return $"{request.Method} {address}";
        }
    }
}