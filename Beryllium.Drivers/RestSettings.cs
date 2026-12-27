using System.Security.Cryptography.X509Certificates;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Drivers
{
    /// <summary>
    /// Where the REST calls of a <see cref="NullDriverBase"/> go, and the certificates of both sides: the one the handler shows
    /// the service as its login (mutual TLS), and, if it is not one Windows trusts, the one the service must have.
    /// Everything is checked when this is made. Make it in the handler's constructor, where a wrong setting stops the
    /// service at startup; found at the first call, it would drop every event.
    /// </summary>
    public sealed class RestSettings
    {
        /// <summary>The section of a driver's settings that <see cref="Read"/> takes.</summary>
        public const string SectionName = "Rest";

        /// <param name="target">The service's address, <c>https</c>, or <c>http</c> when there are no certificates, without login or query. The url of a call is added to its path.</param>
        /// <param name="clientCertificate">Shown to the service; it needs its private key. The handler disposes it.</param>
        /// <param name="trustedCertificateThumbprint">
        /// The SHA-1 thumbprint of the only certificate the service may have. Null accepts any that Windows trusts for the address.
        /// </param>
        /// <exception cref="ArgumentException">One of them cannot be used.</exception>
        public RestSettings(Uri target, X509Certificate2? clientCertificate = null, string? trustedCertificateThumbprint = null)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (AddressProblem(target.OriginalString, clientCertificate is not null || trustedCertificateThumbprint is not null) is { } problem)
            {
                throw new ArgumentException($"The address {problem}", nameof(target));
            }
            if (clientCertificate is { HasPrivateKey: false })
            {
                throw new ArgumentException("The client certificate has no private key.", nameof(clientCertificate));
            }
            if (trustedCertificateThumbprint is not null)
            {
                this.TrustedCertificateThumbprint = CertificateStores.NormalizeThumbprint(trustedCertificateThumbprint)
                    ?? throw new ArgumentException("This is not a certificate thumbprint (40 hex digits).", nameof(trustedCertificateThumbprint));
            }
            this.Target = WithSlash(target);
            this.ClientCertificate = clientCertificate;
        }

        /// <summary>The service's address. Its path ends with "/", so that the url of a call is added to it instead of replacing its last part.</summary>
        public Uri Target { get; }

        /// <summary>The certificate the handler shows the service, with its private key; null when it shows none.</summary>
        public X509Certificate2? ClientCertificate { get; }

        /// <summary>The thumbprint the service's certificate must have; null when Windows decides whether to trust it.</summary>
        public string? TrustedCertificateThumbprint { get; }

        /// <summary>Whether a call must be https, since over http no certificate is shown or checked.</summary>
        internal bool HasCertificates => this.ClientCertificate is not null || this.TrustedCertificateThumbprint is not null;

        /// <summary>
        /// Reads the <c>Rest</c> section of the driver's settings, which the handler's constructor gets: <c>Target</c>, and if needed
        /// <c>ClientCertificateThumbprint</c>, of a certificate in LocalMachine\My or CurrentUser\My whose private key this
        /// account may use, and <c>TrustedCertificateThumbprint</c>.
        /// </summary>
        /// <exception cref="InvalidOperationException">A setting is missing, wrong or unknown; the message names it.</exception>
        public static RestSettings Read(IConfigurationSection driverSettings)
        {
            ArgumentNullException.ThrowIfNull(driverSettings);
            IConfigurationSection rest = driverSettings.GetSection(SectionName);
            const string ClientThumbprint = "ClientCertificateThumbprint";

            // A misspelt thumbprint would otherwise leave the check, or the login, out without a word.
            if (rest.GetChildren().FirstOrDefault(static s => !IsKnown(s.Key)) is { } unknown)
            {
                throw new InvalidOperationException($"{unknown.Path} is not a setting. There are {nameof(Target)}, {ClientThumbprint} and {nameof(TrustedCertificateThumbprint)}.");
            }
            // Nor does one given as a list bind: it reads as not set.
            if (rest.GetChildren().FirstOrDefault(static s => s.GetChildren().Any()) is { } several)
            {
                throw new InvalidOperationException($"{several.Path} is a list or a section; it is one value.");
            }

            string? client = Thumbprint(rest, ClientThumbprint);
            string? trusted = Thumbprint(rest, nameof(TrustedCertificateThumbprint));
            string target = rest[nameof(Target)] ?? "";
            if (AddressProblem(target, client is not null || trusted is not null) is { } problem)
            {
                throw new InvalidOperationException($"{rest.Path}:{nameof(Target)} {problem}");
            }

            try
            {
                return new RestSettings(new Uri(target), client is null ? null : CertificateStores.FindWithKey(client), trusted);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException($"{rest.Path}:{ClientThumbprint}: {ex.Message}", ex);
            }

            static bool IsKnown(string key)
            {
                return new[] { nameof(Target), ClientThumbprint, nameof(TrustedCertificateThumbprint) }.Contains(key, StringComparer.OrdinalIgnoreCase);
            }
        }

        private static string? Thumbprint(IConfigurationSection rest, string name)
        {
            return string.IsNullOrWhiteSpace(rest[name])
                ? null
                : CertificateStores.NormalizeThumbprint(rest[name]!)
                    ?? throw new InvalidOperationException($"{rest.Path}:{name} is not a certificate thumbprint (40 hex digits).");
        }

        /// <summary>What is wrong with the address, without quoting it, since it may hold a login; null when it can be used.</summary>
        private static string? AddressProblem(string address, bool certificates)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                return "must be a whole https:// or http:// address.";
            }
            if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            {
                return "must have no user name, password, query or fragment: .NET would leave them out of the calls.";
            }
            return certificates && uri.Scheme != Uri.UriSchemeHttps
                ? "must be an https:// address: over http:// no certificate is shown or checked."
                : null;
        }

        private static Uri WithSlash(Uri address)
        {
            UriBuilder builder = new(address);
            if (!builder.Path.EndsWith('/'))
            {
                builder.Path += "/";
            }
            return builder.Uri;
        }
    }
}