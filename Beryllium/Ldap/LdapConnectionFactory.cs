using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Beryllium.Options;
using Microsoft.Extensions.Options;
using Novell.Directory.Ldap;

namespace Beryllium.Ldap;

/// <summary>Creates connected and bound LDAP v3 connections (Novell.Directory.Ldap.NETStandard).</summary>
public sealed class LdapConnectionFactory(IOptions<EDirectoryOptions> options, ILogger<LdapConnectionFactory> logger)
{
    private readonly EDirectoryOptions _options = options.Value;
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

    /// <summary>A connection bound as the monitor's account (EDirectory:BindDn).</summary>
    public Task<LdapConnection> CreateBoundConnectionAsync(CancellationToken ct) =>
        CreateBoundConnectionAsync(_options.BindDn, _options.BindPassword, ct);

    /// <summary>
    /// A connection bound as a filter's service account, for its handler to write with. Changes made over it are
    /// not reported to that filter (see <see cref="MonitoredSearch.ServiceAccountDn"/>).
    /// </summary>
    public Task<LdapConnection> CreateServiceAccountConnectionAsync(MonitoredSearch filter, CancellationToken ct) =>
        filter.HasServiceAccount
            ? CreateBoundConnectionAsync(filter.ServiceAccountDn, filter.ServiceAccountPassword, ct)
            : throw new InvalidOperationException($"Filter \"{filter.Name}\" has no ServiceAccountDn.");

    /// <summary>A connection bound with the given credentials (null or empty DN: anonymous).</summary>
    public async Task<LdapConnection> CreateBoundConnectionAsync(string? bindDn, string? bindPassword, CancellationToken ct)
    {
        var o = _options;
        bool anonymous = string.IsNullOrWhiteSpace(bindDn);
        // A DN with an empty password is an unauthenticated bind, which LDAP servers accept as anonymous.
        if (!anonymous && string.IsNullOrEmpty(bindPassword))
            throw new InvalidOperationException($"No password configured for {bindDn}; refusing to bind without one.");
        if (!o.UseSsl && !o.UseStartTls && !anonymous && !o.AllowCleartextBind)
            throw new InvalidOperationException(
                "Refusing to send bind credentials over an unencrypted connection. Enable UseSsl or UseStartTls.");

        if (o.IgnoreCertificateErrors && !_warnedAboutCertificates)
        {
            _warnedAboutCertificates = true;
            logger.LogWarning("Server certificate validation is DISABLED (IgnoreCertificateErrors=true).");
        }

        var connectionOptions = new LdapConnectionOptions().ConfigureRemoteCertificateValidationCallback(ValidateCertificate);
        if (o.UseSsl)
            connectionOptions.UseSsl();

        var connection = new LdapConnection(connectionOptions) { ConnectionTimeout = o.ConnectTimeoutSeconds * 1000 };
        try
        {
            await connection.ConnectAsync(o.Host, o.Port, ct);
            if (!o.UseSsl && o.UseStartTls)
                await connection.StartTlsAsync(ct);
            if (!anonymous)
                await connection.BindAsync(LdapConnection.LdapV3, bindDn, bindPassword ?? "", ct);

            logger.LogDebug("Bound to {Host}:{Port} as {BindDn}", o.Host, o.Port, anonymous ? "(anonymous)" : bindDn);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private bool ValidateCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (_options.IgnoreCertificateErrors)
            return true;

        if (!string.IsNullOrWhiteSpace(_options.TrustedCertificateThumbprint) && certificate is not null)
        {
            using var cert = new X509Certificate2(certificate);
            string pinned = _options.TrustedCertificateThumbprint.Replace(" ", "").Replace(":", "");
            bool ok = string.Equals(cert.Thumbprint, pinned, StringComparison.OrdinalIgnoreCase);
            if (!ok)
                logger.LogError("Server certificate thumbprint {Actual} does not match pinned {Pinned}", cert.Thumbprint, pinned);
            return ok;
        }

        // Default: normal chain and host name validation (the eDirectory CA must be trusted by Windows).
        if (errors != SslPolicyErrors.None)
            logger.LogError("Server certificate rejected: {Errors}", errors);
        return errors == SslPolicyErrors.None;
    }
}
