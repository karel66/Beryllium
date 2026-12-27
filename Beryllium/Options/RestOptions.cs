namespace Beryllium.Options
{
    /// <summary>
    /// The web service a driver's handler calls (section <c>Rest</c> of an entry in Beryllium:Drivers), and the certificates
    /// of both sides. The service only checks it; the handler reads the same section with <c>RestSettings</c> of
    /// Beryllium.Drivers, which the service cannot use, since every handler brings its own copy.
    /// </summary>
    public sealed class RestOptions
    {
        /// <summary>The web service's address, which the url of each call is added to. Required.</summary>
        public string? Target { get; set; }

        /// <summary>
        /// SHA-1 thumbprint of the certificate the handler logs in with (mutual TLS), in LocalMachine\My or CurrentUser\My with
        /// its private key. Empty = none is shown.
        /// </summary>
        public string? ClientCertificateThumbprint { get; set; }

        /// <summary>SHA-1 thumbprint of the only certificate the web service may have. Empty = any that Windows trusts for the address.</summary>
        public string? TrustedCertificateThumbprint { get; set; }

        /// <summary>
        /// What cannot be used, by setting; the same as <c>RestSettings.Read</c> refuses, except that whether the client
        /// certificate is installed is left to that. The address is not quoted, since it may hold a login.
        /// </summary>
        internal IEnumerable<(string Setting, string Text)> Problems()
        {
            bool client = !string.IsNullOrWhiteSpace(this.ClientCertificateThumbprint), trusted = !string.IsNullOrWhiteSpace(this.TrustedCertificateThumbprint);
            if (!Uri.TryCreate(this.Target, UriKind.Absolute, out Uri? address) || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
            {
                yield return (nameof(this.Target), "it must be a whole https:// or http:// address.");
            }
            else if (address.UserInfo.Length > 0 || address.Query.Length > 0 || address.Fragment.Length > 0)
            {
                yield return (nameof(this.Target), "it must have no user name, password, query or fragment: .NET would leave them out of the calls.");
            }
            else if ((client || trusted) && address.Scheme != Uri.UriSchemeHttps)
            {
                yield return (nameof(this.Target), "it must be an https:// address: over http:// no certificate is shown or checked.");
            }
            if (client && ProtectedPassword.NormalizeThumbprint(this.ClientCertificateThumbprint!) is null)
            {
                yield return (nameof(this.ClientCertificateThumbprint), "it is not a certificate thumbprint (40 hex digits).");
            }
            if (trusted && ProtectedPassword.NormalizeThumbprint(this.TrustedCertificateThumbprint!) is null)
            {
                yield return (nameof(this.TrustedCertificateThumbprint), "it is not a certificate thumbprint (40 hex digits).");
            }
        }
    }
}