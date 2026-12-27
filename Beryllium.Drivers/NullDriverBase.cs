using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

using Beryllium.API;

namespace Beryllium.Drivers
{
    /// <summary>
    /// A base for handlers: override the method of each event type to act on (the others do nothing), and change
    /// eDirectory with the <see cref="SourceChanges"/> it gets. What <see cref="IDirectoryChangeHandler"/> says of a handler's
    /// constructor, parallel calls and disposal holds here too.
    /// <para>
    /// The changes are collected and applied as the WriterAccount after the event method is done; so a handler does not
    /// see whether a write succeeded, and an event method that throws writes nothing. Each event has its own
    /// <c>SourceChanges</c>; do not keep it for later: once the method is done, it takes no more changes.
    /// </para>
    /// </summary>
    public abstract class NullDriverBase : IDirectoryChangeHandler, IAsyncDisposable
    {
        private readonly RestClient _rest;
        private readonly RestSettings? _settings;
        private int _disposed;

        /// <summary>Creates the handler. Nothing is called or connected yet.</summary>
        protected NullDriverBase()
        {
            this._rest = new RestClient(CreateHttpClient);
        }

        /// <summary>
        /// Creates a handler whose REST calls go to the service of <paramref name="rest"/>, with its certificates. Nothing is
        /// called or connected yet. The client certificate is disposed with the handler.
        /// </summary>
        protected NullDriverBase(RestSettings rest)
        {
            ArgumentNullException.ThrowIfNull(rest);
            this._settings = rest;
            this._rest = new RestClient(CreateHttpClient, rest);
        }

        /// <summary>
        /// Calls the method for the type of <paramref name="change"/> and returns the changes it made, or null when there are
        /// none. Beryllium calls this; a handler overrides the event methods.
        /// </summary>
        public async Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(change);
            SourceChanges source = new(change.Dn);
            try
            {
                await (change.ChangeType switch
                {
                    DirectoryChangeType.Add => OnAdd(change, source, cancellationToken),
                    DirectoryChangeType.Modify => OnModify(change, source, cancellationToken),
                    DirectoryChangeType.Delete => OnDelete(change, source, cancellationToken),
                    DirectoryChangeType.ModDn => OnModDn(change, source, cancellationToken),
                    DirectoryChangeType.PasswordChange => OnPasswordChange(change, source, cancellationToken),
                    _ => OnOther(change, source, cancellationToken),
                });
            }
            finally
            {
                _ = source.Close(); // also when it threw: a task still running must hear that its changes are not written
            }
            return source.Close();
        }

        /// <summary>The entry was created. It has all its attributes by now; read them with <see cref="IDirectoryReader"/>.</summary>
        protected virtual async Task OnAdd(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) { }

        /// <summary>A value of an attribute was added or removed (see <see cref="DirectoryChangeEvent.AttributeChanges"/>).</summary>
        protected virtual async Task OnModify(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) { }

        /// <summary>The entry was deleted, so change only others (<see cref="SourceChanges.Entry"/>): eDirectory refuses changes to this one.</summary>
        protected virtual async Task OnDelete(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) { }

        /// <summary>The entry was renamed or moved, from <see cref="DirectoryChangeEvent.PreviousDn"/> to <see cref="DirectoryChangeEvent.Dn"/>.</summary>
        protected virtual async Task OnModDn(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) { }

        /// <summary>The entry's password was changed. The password itself is never reported.</summary>
        protected virtual async Task OnPasswordChange(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) { }

        /// <summary>Any other event the driver is configured for (see <see cref="DirectoryChangeEvent.EventType"/>).</summary>
        protected virtual async Task OnOther(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) { }

        /// <summary>
        /// Calls a REST service and ignores what it answers, apart from its status. When the service cannot be reached, gives no
        /// answer in time or says that it is busy (408, 429, 502, 503, 504), this throws <see cref="TransientHandlerException"/>:
        /// let it pass, and the event is handled again later. So the service can get the same call twice; send it
        /// <see cref="DirectoryChangeEvent.DeliveryId"/> if it must recognise repeats.
        /// </summary>
        /// <param name="method">The HTTP method.</param>
        /// <param name="url">The address, whole, or added to the <see cref="RestSettings.Target"/> (or relative to the <c>BaseAddress</c> of <see cref="CreateHttpClient"/>).</param>
        /// <param name="body">What to send, as JSON; null sends no body.</param>
        /// <param name="cancellationToken">The event method's.</param>
        /// <exception cref="TransientHandlerException">The service cannot take the call for now.</exception>
        /// <exception cref="InvalidOperationException">The <see cref="RestSettings"/> have certificates, and the address is not https. Nothing is sent.</exception>
        /// <exception cref="HttpRequestException">
        /// Any other status that is not a success, also 500 or a redirect; <see cref="HttpRequestException.StatusCode"/> has it. Unless the
        /// handler catches this, the event is logged and dropped.
        /// </exception>
        protected Task CallRestAsync(HttpMethod method, string url, object? body, CancellationToken cancellationToken)
        {
            return this._rest.CallAsync(method, url, body, static (_, _) => Task.FromResult(true), cancellationToken);
        }

        /// <summary>
        /// Calls a REST service like <see cref="CallRestAsync(HttpMethod, string, object?, CancellationToken)"/> and returns its
        /// answer, read as JSON; null (the default of <typeparamref name="T"/>) when it has no body. An answer that is not such
        /// JSON throws <see cref="System.Text.Json.JsonException"/>.
        /// </summary>
        protected Task<T?> CallRestAsync<T>(HttpMethod method, string url, object? body, CancellationToken cancellationToken)
        {
            return this._rest.CallAsync(method, url, body, RestClient.ReadJsonAsync<T>, cancellationToken);
        }

        /// <summary>
        /// Makes the client of <c>CallRestAsync</c>, at the first call; all workers share it, and it is disposed with the
        /// handler. It has the address and the certificates of the <see cref="RestSettings"/> given to the constructor. Override it
        /// to set another login or the timeout (100 seconds otherwise), on the client this returns or on one of your own, which
        /// has no certificates unless you set them. Read and check the settings for it in the handler's constructor: there a wrong one
        /// stops the service at startup, but here it fails, and drops, every event.
        /// <para>
        /// This client does not follow redirects: they would turn a POST into a GET without its body, whose success would pass
        /// for the call's. Set <see cref="SocketsHttpHandler.AllowAutoRedirect"/> to false on one of your own too.
        /// </para>
        /// </summary>
        protected virtual HttpClient CreateHttpClient()
        {
            // A connection kept open for good would never notice that the service's name points to another address.
            SocketsHttpHandler http = new() { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
            if (this._settings?.ClientCertificate is { } certificate)
            {
                // Not ClientCertificates: from those, .NET leaves one out without a word when it does not match the issuers the
                // service names. This one is always shown, with its intermediate certificates as far as Windows has them.
                http.SslOptions.ClientCertificateContext = SslStreamCertificateContext.Create(certificate, additionalCertificates: null, offline: true);
            }
            if (this._settings?.TrustedCertificateThumbprint is { } trusted)
            {
                http.SslOptions.RemoteCertificateValidationCallback = (_, shown, _, _) => IsTrusted(shown, trusted);
            }
            return new HttpClient(http) { BaseAddress = this._settings?.Target };
        }

        /// <summary>Throws rather than returning false, which would leave the thumbprints out of the error.</summary>
        private static bool IsTrusted(X509Certificate? shown, string trusted)
        {
            string? thumbprint = shown?.GetCertHashString();
            if (!string.Equals(thumbprint, trusted, StringComparison.OrdinalIgnoreCase))
            {
                throw new AuthenticationException($"The service's certificate has the thumbprint {thumbprint ?? "(none)"}, not {trusted} as set.");
            }
            return true;
        }

        /// <summary>
        /// Override this to end what the handler started (timers, threads, connections) when the service stops or the handlers
        /// are paused. <c>CallRestAsync</c> still works in it. A handler can implement <see cref="IDisposable"/> instead.
        /// </summary>
        protected virtual ValueTask DisposeHandlerAsync()
        {
            return ValueTask.CompletedTask;
        }

        /// <summary>Beryllium calls this when it is done with the handler; override <see cref="DisposeHandlerAsync"/>.</summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref this._disposed, 1) != 0)
            {
                return; // also when it comes from the handler's Dispose below, which may forward to this
            }

            try
            {
                await DisposeHandlerAsync();
            }
            finally
            {
                try
                {
                    // Beryllium calls only DisposeAsync when a handler has both, so a handler's own Dispose would be left out.
                    (this as IDisposable)?.Dispose();
                }
                finally
                {
                    try
                    {
                        this._rest.Dispose(); // may fail in a client of the handler's own
                    }
                    finally
                    {
                        this._settings?.ClientCertificate?.Dispose();
                    }
                }
            }
            GC.SuppressFinalize(this);
        }
    }
}