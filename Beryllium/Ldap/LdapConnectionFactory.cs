using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Ldap
{
    /// <summary>Creates connected and bound LDAP v3 connections (Novell.Directory.Ldap.NETStandard).</summary>
    public sealed class LdapConnectionFactory(BerylliumOptions options, ILogger<LdapConnectionFactory> logger, TimeProvider? time = null)
    {
        private readonly BerylliumOptions _options = options;
        private readonly TimeProvider _time = time ?? TimeProvider.System;
        private bool _warnedAboutCertificates;

        /// <summary>
        /// Search constraints for general searches (the integration tests use them): no client-side result limit
        /// (the library default is 1000), no time limit and no referral following.
        /// </summary>
        public static LdapSearchConstraints SearchConstraints => new()
        {
            MaxResults = 0,
            ServerTimeLimit = 0,
            ReferralFollowing = false,
        };

        /// <summary>A connection bound as the monitor's account (Beryllium:Credentials; anonymous when not set).</summary>
        public Task<LdapConnection> CreateBoundConnectionAsync(CancellationToken ct) =>
            CreateBoundConnectionAsync(this._options.Credentials, ct);

        /// <summary>A connection bound with configured credentials, decrypting the password (no user: anonymous).</summary>
        public Task<LdapConnection> CreateBoundConnectionAsync(Credentials? credentials, CancellationToken ct)
        {
            if (credentials?.Dn is not { } dn)
            {
                return CreateBoundConnectionAsync(null, null, ct);
            }
            if (string.IsNullOrWhiteSpace(credentials.Password))
            {
                throw new InvalidOperationException($"No password configured for {dn}; refusing to bind without one.");
            }
            return CreateBoundConnectionAsync(dn, ProtectedPassword.Unprotect(credentials.Password), ct);
        }

        /// <summary>A connection bound with the given credentials (null or empty DN: anonymous).</summary>
        public async Task<LdapConnection> CreateBoundConnectionAsync(string? bindDn, string? bindPassword, CancellationToken ct)
        {
            bool anonymous = string.IsNullOrWhiteSpace(bindDn);
            // A DN with an empty password is an unauthenticated bind, which LDAP servers accept as anonymous.
            if (!anonymous && string.IsNullOrEmpty(bindPassword))
            {
                throw new InvalidOperationException($"No password configured for {bindDn}; refusing to bind without one.");
            }

            if (!this._options.UseSsl && !this._options.UseStartTls && !anonymous && !this._options.AllowCleartextBind)
            {
                throw new InvalidOperationException(
                    "Refusing to send bind credentials over an unencrypted connection. Enable UseSsl or UseStartTls.");
            }

            if (this._options.IgnoreCertificateErrors && !this._warnedAboutCertificates)
            {
                this._warnedAboutCertificates = true;
                logger.LogWarning("Server certificate validation is DISABLED (IgnoreCertificateErrors=true).");
            }

            LdapConnectionOptions connectionOptions = new LdapConnectionOptions().ConfigureRemoteCertificateValidationCallback(ValidateCertificate);
            if (this._options.UseSsl)
            {
                _ = connectionOptions.UseSsl();
            }

            LdapConnection connection = new(connectionOptions) { ConnectionTimeout = this._options.ConnectTimeoutSeconds * 1000 };
            TimeSpan limit = TimeSpan.FromSeconds(Math.Max(1, this._options.ConnectTimeoutSeconds));
            try
            {
                await Limited(token => connection.ConnectAsync(this._options.Host, this._options.Port, token), connection, limit, "connect", ct, this._time);
                if (!this._options.UseSsl && this._options.UseStartTls)
                {
                    await Limited(token => connection.StartTlsAsync(token), connection, limit, "StartTLS", ct, this._time);
                }

                if (!anonymous)
                {
                    await Limited(token => connection.BindAsync(LdapConnection.LdapV3, bindDn, bindPassword ?? "", token), connection, limit, "bind", ct, this._time);
                }

                logger.LogDebug("Bound to {Host}:{Port} as {User}", this._options.Host, this._options.Port, anonymous ? "(anonymous)" : bindDn);
                return connection;
            }
            catch
            {
                // Not waited for: after a timeout, the step still under way may hold the lock that closing needs.
                _ = Task.Run(() =>
                {
                    try { connection.Dispose(); } catch { /* already broken */ }
                }, CancellationToken.None);
                throw;
            }
        }

        /// <summary>
        /// Waits for one step of opening <paramref name="connection"/> (or another request on it) for at most
        /// <paramref name="limit"/> (see <see cref="LdapWait"/>). Novell's TCP connect has a timeout, but the TLS handshake,
        /// the bind and other requests wait for the server's answer for ever, so a server that accepts the connection and
        /// then stalls would hang the session start. On timeout or cancellation the connection is
        /// dropped, without waiting (a StartTLS under way holds the lock Disconnect needs, so that thread may stay blocked
        /// until the server closes the connection). The step's token is cancelled then too, for those that heed it.
        /// </summary>
        internal static Task Limited(Func<CancellationToken, Task> start, LdapConnection connection, TimeSpan limit, string what,
            CancellationToken ct, TimeProvider? time = null) =>
            LdapWait.LimitAsync(start, limit, time ?? TimeProvider.System, $"No answer to the {what} within {limit.TotalSeconds:0} s.",
                _ => Drop(connection), ct);

        /// <inheritdoc cref="Limited(Func{CancellationToken, Task}, LdapConnection, TimeSpan, string, CancellationToken, TimeProvider?)"/>
        internal static Task<T> Limited<T>(Func<CancellationToken, Task<T>> start, LdapConnection connection, TimeSpan limit, string what,
            CancellationToken ct, TimeProvider? time = null) =>
            LdapWait.LimitAsync(start, limit, time ?? TimeProvider.System, $"No answer to the {what} within {limit.TotalSeconds:0} s.",
                _ => Drop(connection), ct);

        /// <summary>Disconnects <paramref name="connection"/> on the thread pool, without waiting (see <see cref="Limited"/>).</summary>
        internal static void Drop(LdapConnection connection) =>
            _ = Task.Run(() =>
            {
                try { connection.Disconnect(); } catch { /* already broken */ }
            }, CancellationToken.None);

        private bool ValidateCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
        {
            if (this._options.IgnoreCertificateErrors)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(this._options.TrustedCertificateThumbprint) && certificate is not null)
            {
                using X509Certificate2 cert = new(certificate);
                string? pinned = ProtectedPassword.NormalizeThumbprint(this._options.TrustedCertificateThumbprint);
                bool ok = string.Equals(cert.Thumbprint, pinned, StringComparison.OrdinalIgnoreCase);
                if (!ok)
                {
                    logger.LogError("Server certificate thumbprint {Actual} does not match pinned {Pinned}", cert.Thumbprint, pinned);
                }

                return ok;
            }

            // Default: normal chain and host name validation (the eDirectory CA must be trusted by Windows).
            if (errors != SslPolicyErrors.None)
            {
                logger.LogError("Server certificate rejected: {Errors}", errors);
            }

            return errors == SslPolicyErrors.None;
        }
    }
}