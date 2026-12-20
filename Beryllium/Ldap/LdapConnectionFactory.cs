using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Ldap
{
    /// <summary>Creates connected and bound LDAP v3 connections (Novell.Directory.Ldap.NETStandard).</summary>
    public sealed class LdapConnectionFactory(BerylliumOptions options, ILogger<LdapConnectionFactory> logger)
    {
        private readonly BerylliumOptions _options = options;
        private bool _warnedAboutCertificates;

        /// <summary>
        /// Search constraints for general searches (the integration tests use them): no client-side result limit
        /// (the library default is 1000), no time limit and no referral following. The per-event filter check
        /// uses its own constraints with a time limit (see FilterWorker).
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
            BerylliumOptions o = this._options;
            bool anonymous = string.IsNullOrWhiteSpace(bindDn);
            // A DN with an empty password is an unauthenticated bind, which LDAP servers accept as anonymous.
            if (!anonymous && string.IsNullOrEmpty(bindPassword))
            {
                throw new InvalidOperationException($"No password configured for {bindDn}; refusing to bind without one.");
            }

            if (!o.UseSsl && !o.UseStartTls && !anonymous && !o.AllowCleartextBind)
            {
                throw new InvalidOperationException(
                    "Refusing to send bind credentials over an unencrypted connection. Enable UseSsl or UseStartTls.");
            }

            if (o.IgnoreCertificateErrors && !this._warnedAboutCertificates)
            {
                this._warnedAboutCertificates = true;
                logger.LogWarning("Server certificate validation is DISABLED (IgnoreCertificateErrors=true).");
            }

            LdapConnectionOptions connectionOptions = new LdapConnectionOptions().ConfigureRemoteCertificateValidationCallback(ValidateCertificate);
            if (o.UseSsl)
            {
                connectionOptions.UseSsl();
            }

            LdapConnection connection = new(connectionOptions) { ConnectionTimeout = o.ConnectTimeoutSeconds * 1000 };
            TimeSpan limit = TimeSpan.FromSeconds(Math.Max(1, o.ConnectTimeoutSeconds));
            try
            {
                await Limited(() => connection.ConnectAsync(o.Host, o.Port, ct), connection, limit, "connect", ct);
                if (!o.UseSsl && o.UseStartTls)
                {
                    await Limited(() => connection.StartTlsAsync(ct), connection, limit, "StartTLS", ct);
                }

                if (!anonymous)
                {
                    await Limited(() => connection.BindAsync(LdapConnection.LdapV3, bindDn, bindPassword ?? "", ct), connection, limit, "bind", ct);
                }

                logger.LogDebug("Bound to {Host}:{Port} as {User}", o.Host, o.Port, anonymous ? "(anonymous)" : bindDn);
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
        /// <paramref name="limit"/>. Novell's TCP connect has a timeout, but the TLS handshake, the bind and other requests
        /// wait for the server's answer for ever, so a server that accepts the connection and then stalls would hang the
        /// session start or a check thread. Novell's async methods wait for the answer synchronously (Monitor.Wait) before
        /// they return a task, so the step runs on the thread pool: only then can the caller stop waiting. On timeout or
        /// cancellation the connection is dropped, without waiting (a StartTLS under way holds the lock Disconnect needs, so
        /// that thread may stay blocked until the server closes the connection), and the step's late failure is observed.
        /// A step that finishes just as the wait times out counts with its own result or error, so the caller sees either
        /// that or an LDAP timeout (a connection error), never a bare <see cref="TimeoutException"/>.
        /// </summary>
        internal static async Task Limited(Func<Task> start, LdapConnection connection, TimeSpan limit, string what, CancellationToken ct)
        {
            Task step = Task.Run(start, CancellationToken.None);
            try
            {
                await step.WaitAsync(limit, ct);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                if (step.IsCompleted && !ct.IsCancellationRequested)
                {
                    // The step finished just as the wait timed out: its own result or error counts.
                    await step;
                    return;
                }

                _ = step.ContinueWith(static t => t.Exception, TaskScheduler.Default);
                _ = Task.Run(() =>
                {
                    try { connection.Disconnect(); } catch { /* already broken */ }
                }, CancellationToken.None);
                if (ex is TimeoutException)
                {
                    string why = $"No answer to the {what} within {limit.TotalSeconds:0} s.";
                    throw new LdapException(why, LdapException.LdapTimeout, why);
                }
                throw;
            }
        }

        /// <inheritdoc cref="Limited(Func{Task}, LdapConnection, TimeSpan, string, CancellationToken)"/>
        internal static async Task<T> Limited<T>(Func<Task<T>> start, LdapConnection connection, TimeSpan limit, string what, CancellationToken ct)
        {
            T result = default!;
            // A block body, so the lambda is a Func<Task> and this calls the overload above, not itself.
            await Limited(async () => { result = await start(); }, connection, limit, what, ct);
            return result;
        }

        private bool ValidateCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
        {
            if (this._options.IgnoreCertificateErrors)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(this._options.TrustedCertificateThumbprint) && certificate is not null)
            {
                using X509Certificate2 cert = new(certificate);
                string pinned = this._options.TrustedCertificateThumbprint.Replace(" ", "").Replace(":", "");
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