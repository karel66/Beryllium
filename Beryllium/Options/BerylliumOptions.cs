using Beryllium.Ldap;

namespace Beryllium.Options;

public sealed class BerylliumOptions
{
    public const string SectionName = "Beryllium";

    /// <summary>eDirectory LDAP server host name (must match the server certificate when using TLS).</summary>
    public string Host { get; set; } = "";

    public int Port { get; set; } = 636;

    /// <summary>LDAPS (port 636).</summary>
    public bool UseSsl { get; set; } = true;

    /// <summary>StartTLS on a plain port (389). Ignored when <see cref="UseSsl"/> is true.</summary>
    public bool UseStartTls { get; set; }

    /// <summary>Allow a simple bind over an unencrypted connection. Never enable in production.</summary>
    public bool AllowCleartextBind { get; set; }

    /// <summary>
    /// The account the monitor binds with: <c>User</c> is its full LDAP DN, <c>Password</c> its password encrypted with
    /// <c>Beryllium.exe --protect</c>. Event monitoring needs an administrative account. Not set = anonymous bind.
    /// </summary>
    public Credentials? Credentials { get; set; }

    /// <summary>Which certificates <c>Beryllium.exe --protect</c> encrypts passwords for. The service itself does not use it.</summary>
    public EncryptionOptions Encryption { get; set; } = new();

    /// <summary>Settings for filters that send their changes to a URL (section <c>Beryllium:Rest</c>).</summary>
    public RestOptions Rest { get; set; } = new();

    /// <summary>Where the service's metrics go besides dotnet-counters (section <c>Beryllium:Metrics</c>).</summary>
    public MetricsOptions Metrics { get; set; } = new();

    /// <summary>The LDAP connections kept for the filters' accounts to write back with (section <c>Beryllium:Pool</c>).</summary>
    public LdapPoolOptions Pool { get; set; } = new();

    /// <summary>Optional SHA-1 thumbprint to pin the server certificate (replaces normal chain validation).</summary>
    public string? TrustedCertificateThumbprint { get; set; }

    /// <summary>Accept any server certificate. For lab use only.</summary>
    public bool IgnoreCertificateErrors { get; set; }

    public int ConnectTimeoutSeconds { get; set; } = 30;

    /// <summary>Interval of the root DSE read that checks the event connection is alive. 0 disables it.</summary>
    public int KeepAliveSeconds { get; set; } = 60;

    public int ReconnectDelaySeconds { get; set; } = 5;

    public int MaxReconnectDelaySeconds { get; set; } = 300;

    /// <summary>
    /// eDirectory event types to subscribe to: names from <see cref="EdirEventType"/> or raw numbers.
    /// Empty = <see cref="DefaultEventTypes"/>. (Defaults are not set on the property itself because the
    /// configuration binder appends configured items to existing collection values.)
    /// </summary>
    public EdirEventType[] EventTypes { get; set; } = [];

    public EdirEventType[] EffectiveEventTypes => EventTypes.Length > 0 ? EventTypes : DefaultEventTypes;

    public static readonly EdirEventType[] DefaultEventTypes =
    [
        EdirEventType.CreateEntry,
        EdirEventType.DeleteEntry,
        EdirEventType.RenameEntry,
        EdirEventType.MoveSourceEntry,
        EdirEventType.MoveDestEntry,
        EdirEventType.AddValue,
        EdirEventType.DeleteValue,
        EdirEventType.DeleteAttribute,
        EdirEventType.ChangePassword,
    ];

    /// <summary>Attributes whose changes are ignored (case-insensitive).</summary>
    public List<string> IgnoredAttributes { get; set; } = [];

    /// <summary>
    /// Value events on these attributes are never reported (password changes are reported from the ChangePassword event).
    /// </summary>
    /// <remarks>Empty = <see cref="DefaultPasswordAttributes"/>.</remarks>
    public string[] PasswordAttributes { get; set; } = [];

    public string[] EffectivePasswordAttributes => PasswordAttributes.Length > 0 ? PasswordAttributes : DefaultPasswordAttributes;

    /// <summary>
    /// An LDAP password change on eDirectory shows up as new values of privateKey and publicKey (the NDS key
    /// pair is regenerated), not of userPassword; privateKey values must never be reported.
    /// </summary>
    public static readonly string[] DefaultPasswordAttributes =
        ["userPassword", "nspmPassword", "nspmDistributionPassword", "privateKey", "publicKey"];

    /// <summary>
    /// Keep each event on disk until its handler has run, so events queued when the service stops, crashes or
    /// reconnects are handled when it runs again (at least once: one being handled at that moment is handled again).
    /// </summary>
    public bool PersistPendingEvents { get; set; } = true;

    /// <summary>
    /// Folder for those events, one subfolder per filter. Empty = %ProgramData%\Beryllium\PendingEvents;
    /// a relative path is taken from the program folder.
    /// </summary>
    public string PendingEventsDirectory { get; set; } = "";

    /// <summary>
    /// Threads that check events against the filters' LDAP filters as they arrive, shared by all filters, 1 to
    /// <see cref="MonitoredSearch.MaxWorkers"/>. Each has one LDAP connection. An entry's events always go to the same
    /// thread, so they are checked in event order. Default 2.
    /// </summary>
    public int FilterCheckWorkers { get; set; } = 2;

    public string EffectivePendingEventsDirectory => string.IsNullOrWhiteSpace(PendingEventsDirectory)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Beryllium", "PendingEvents")
        : Path.GetFullPath(PendingEventsDirectory, AppContext.BaseDirectory);

    /// <summary>The parts of the tree to report on (config key Beryllium:Filters).</summary>
    public List<MonitoredSearch> Filters { get; set; } = [];
}

/// <summary>LDAP search scope (config values: Base, OneLevel, Subtree).</summary>
public enum SearchScope
{
    Base,
    OneLevel,
    Subtree,
}

public static class SearchScopeExtensions
{
    /// <summary>Novell.Directory.Ldap scope constant.</summary>
    public static int ToLdapScope(this SearchScope scope) => scope switch
    {
        SearchScope.Base => Novell.Directory.Ldap.LdapConnection.ScopeBase,
        SearchScope.OneLevel => Novell.Directory.Ldap.LdapConnection.ScopeOne,
        _ => Novell.Directory.Ldap.LdapConnection.ScopeSub,
    };
}

[Flags]
public enum ChangeTypes
{
    Add = 1,
    Delete = 2,
    Modify = 4,
    ModDn = 8,
    PasswordChange = 16,
    Other = 32,
    All = Add | Delete | Modify | ModDn | PasswordChange | Other,
}

/// <summary>
/// A subtree to report on. eDirectory events are server-wide; only events for entries under
/// <see cref="BaseDn"/> (per <see cref="Scope"/>) that match <see cref="Filter"/> are reported.
/// </summary>
public sealed class MonitoredSearch
{
    /// <summary>
    /// Unique name, used in logs and sent with each change. It also names the filter's pending-events folder, so events
    /// still queued under an old name are not handled after a rename.
    /// </summary>
    public string Name { get; set; } = "";

    public string BaseDn { get; set; } = "";

    public SearchScope Scope { get; set; } = SearchScope.Subtree;

    /// <summary>
    /// LDAP filter an entry must match. Checked per event with a base search on the entry (skipped for
    /// "(objectClass=*)"); deletes and entries that can no longer be read are reported on scope alone.
    /// </summary>
    public string Filter { get; set; } = "(objectClass=*)";

    /// <summary>Attributes to monitor. Empty = all user attributes.</summary>
    public List<string> Attributes { get; set; } = [];

    public ChangeTypes ChangeTypes { get; set; } = ChangeTypes.All;

    /// <summary>
    /// The account that acts on this filter's changes (config: <c>"Account": { "User": "&lt;dn&gt;", "Password":
    /// "&lt;protected password&gt;" }</c>). Changes made by this account are not reported to this filter, so the filter
    /// never reacts to its own writes (loopback prevention); other filters still see them. Its DN is also sent to the
    /// <see cref="Url"/> with each event. With a <c>Password</c>, Beryllium binds as this account to apply the LDIF
    /// records a receiver answers with (write-back, see <see cref="Handlers.WriteBack"/>); without one, a receiver
    /// that answers with records gets them refused. Not set = no account, nothing skipped, no write-back.
    /// </summary>
    public Credentials? Account { get; set; }

    /// <summary>
    /// Where the filter's changes are sent, as JSON with an HTTP POST (see <see cref="Handlers.RestHandler"/>). Required.
    /// Must be https, or http to this computer (localhost).
    /// </summary>
    public string? Url { get; set; }

    /// <summary>Most worker threads a filter may have (<see cref="Workers"/>).</summary>
    public const int MaxWorkers = 32;

    /// <summary>
    /// Worker threads (lanes) for this filter, 1 to <see cref="MaxWorkers"/>. Each event goes to the lane chosen by its
    /// entry's DN, so changes to one entry are still handled one at a time and in order, while different entries are
    /// handled in parallel. Workers only deliver changes; they hold no LDAP connection (the filter is checked earlier,
    /// see <see cref="BerylliumOptions.FilterCheckWorkers"/>). Default 1: strict event order.
    /// </summary>
    public int Workers { get; set; } = 1;

    /// <summary>The DN of the filter's account (<see cref="Account"/>), or null.</summary>
    public string? ServiceAccountDn => Account?.Dn?.Trim();

    public bool HasServiceAccount => ServiceAccountDn is not null;

    /// <summary>The account has a password, so Beryllium can bind as it to write back.</summary>
    public bool CanWriteBack => HasServiceAccount && !string.IsNullOrWhiteSpace(Account!.Password);

    /// <summary>Configuration errors in the account and URL of the filter at <paramref name="index"/>.</summary>
    public IEnumerable<string> Problems(int index)
    {
        string at = $"{BerylliumOptions.SectionName}:Filters:{index}";
        foreach (string problem in Account?.Problems($"{at}:Account", $"filter \"{Name}\"", passwordRequired: false) ?? [])
        {
            yield return problem;
        }

        if (UrlProblem(Url) is { } why)
        {
            yield return $"{at}:Url (filter \"{Name}\"): {why}";
        }

        if (Workers is < 1 or > MaxWorkers)
        {
            yield return $"{at}:Workers (filter \"{Name}\"): {Workers} is not between 1 and {MaxWorkers}.";
        }
    }

    /// <summary>Why <paramref name="url"/> cannot be posted to, or null when it can.</summary>
    public static string? UrlProblem(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "no Url is set; it is required (the URL the filter's changes are posted to).";
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return $"\"{url}\" is not an absolute http or https URL.";
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            return $"\"{url}\" must use https (plain http is allowed only to localhost).";
        }

        return null;
    }

    public override string ToString() =>
        Name + (HasServiceAccount ? $" (account {ServiceAccountDn})" : "") + $" → {Url}";
}

/// <summary>
/// Fails startup when the monitor's credentials are half configured, its user is not an LDAP DN or its password does
/// not decrypt on this computer, when a filter's Account is not an LDAP DN, has a password that does not decrypt or
/// differs from another filter's for the same account, when its Url is missing or cannot be posted to, when Rest:Seed
/// is missing, malformed or does not decrypt here, or when the Pool or Metrics settings are out of range.
/// </summary>
public sealed class SettingsValidator : Microsoft.Extensions.Options.IValidateOptions<BerylliumOptions>
{
    public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, BerylliumOptions options)
    {
        var problems = (options.Credentials?.Problems($"{BerylliumOptions.SectionName}:Credentials", "monitor account") ?? [])
            .Concat(options.Filters.SelectMany((f, i) => f.Problems(i)))
            .Concat(Http.RequestSigner.SeedProblem(options.Rest.Seed) is { } seed ? [$"{BerylliumOptions.SectionName}:Rest:Seed: {seed}"] : [])
            .Concat(options.Metrics.Problem() is { } metrics ? [$"{BerylliumOptions.SectionName}:Metrics: {metrics}"] : [])
            .Concat(options.Pool.Problem() is { } pool ? [$"{BerylliumOptions.SectionName}:Pool: {pool}"] : [])
            .Concat(AccountPasswordConflicts(options.Filters))
            .Concat(options.FilterCheckWorkers is < 1 or > MonitoredSearch.MaxWorkers
                ? [$"{BerylliumOptions.SectionName}:FilterCheckWorkers: {options.FilterCheckWorkers} is not between 1 and {MonitoredSearch.MaxWorkers}."]
                : [])
            .ToList();
        return problems.Count == 0
            ? Microsoft.Extensions.Options.ValidateOptionsResult.Success
            : Microsoft.Extensions.Options.ValidateOptionsResult.Fail(problems);
    }

    /// <summary>
    /// Filters that share an account share its pooled connections, so they must agree on its password. Values are
    /// compared decrypted: each run of <c>--protect</c> gives a different value for the same password. Filters that
    /// leave the password out only use the account for loopback prevention and never conflict.
    /// </summary>
    private static IEnumerable<string> AccountPasswordConflicts(List<MonitoredSearch> filters)
    {
        var groups = filters
            .Select((filter, index) => (filter, index))
            .Where(f => f.filter.CanWriteBack && ProtectedPassword.Problem(f.filter.Account!.Password!) is null)
            .GroupBy(f => Monitoring.DN.Normalize(f.filter.ServiceAccountDn!), StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var first = group.First();
            string password = ProtectedPassword.Unprotect(first.filter.Account!.Password!);
            foreach (var other in group.Skip(1))
            {
                if (ProtectedPassword.Unprotect(other.filter.Account!.Password!) != password)
                {
                    yield return $"{BerylliumOptions.SectionName}:Filters:{other.index}:Account (filter \"{other.filter.Name}\"): " +
                        $"the Password of {other.filter.ServiceAccountDn} differs from the one of filter \"{first.filter.Name}\"; " +
                        "filters with the same account share its connections and need the same password.";
                }
            }
        }
    }
}

/// <summary>
/// The LDAP connections Beryllium keeps per filter account for write-back (section <c>Beryllium:Pool</c>, see
/// <see cref="LdapConnectionPool"/>). Binding takes a TLS handshake and a bind per connection, so connections are
/// reused across events instead of being opened and closed for every change written back.
/// </summary>
public sealed class LdapPoolOptions
{
    /// <summary>Most connections per account. An account gets as many as its filters have workers, up to this.</summary>
    public int MaxConnectionsPerAccount { get; set; } = 8;

    /// <summary>
    /// A connection that has been idle this long is checked with a root DSE read before it is used again, because
    /// eDirectory, firewalls and load balancers drop idle connections without telling the client. 0 = check every time.
    /// </summary>
    public int ValidateAfterSeconds { get; set; } = 60;

    /// <summary>A connection idle this long is closed; the next write-back opens a new one.</summary>
    public int IdleTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Longest wait for eDirectory to answer one write-back operation. A server that takes the request and never
    /// answers, or a connection dropped without a word, would otherwise hold the entry's worker and the pooled
    /// connection forever; after this long the connection is closed and the operation tried again on a new one.
    /// </summary>
    public int OperationTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// After eDirectory refuses an account's bind (wrong or expired password, account locked), write-back does not try
    /// that bind again for this long, so failed binds from every worker cannot trip intruder detection and lock the
    /// account. 0 = try on the next write-back.
    /// </summary>
    public int BindPauseSeconds { get; set; } = 300;

    /// <summary>Why the settings cannot be used, or null.</summary>
    public string? Problem()
    {
        if (this.MaxConnectionsPerAccount is < 1 or > MonitoredSearch.MaxWorkers)
        {
            return $"MaxConnectionsPerAccount {this.MaxConnectionsPerAccount} is not between 1 and {MonitoredSearch.MaxWorkers}.";
        }
        if (this.ValidateAfterSeconds is < 0 or > 86_400)
        {
            return $"ValidateAfterSeconds {this.ValidateAfterSeconds} is not between 0 and 86400.";
        }
        if (this.IdleTimeoutSeconds is < 1 or > 86_400)
        {
            return $"IdleTimeoutSeconds {this.IdleTimeoutSeconds} is not between 1 and 86400.";
        }
        if (this.OperationTimeoutSeconds is < 1 or > 3_600)
        {
            return $"OperationTimeoutSeconds {this.OperationTimeoutSeconds} is not between 1 and 3600.";
        }
        if (this.BindPauseSeconds is < 0 or > 86_400)
        {
            return $"BindPauseSeconds {this.BindPauseSeconds} is not between 0 and 86400.";
        }
        return null;
    }
}

/// <summary>Settings for <c>Beryllium.exe --protect</c> (section <c>Beryllium:Encryption</c>).</summary>
public sealed class EncryptionOptions
{
    /// <summary>
    /// Certificates to encrypt passwords for, each a thumbprint (in LocalMachine\My or CurrentUser\My) or the path of a
    /// certificate file such as a .cer. A value decrypts with any of them, so listing the old and the new certificate
    /// while replacing one keeps every value readable.
    /// </summary>
    public List<string> Certificates { get; set; } = [];
}

/// <summary>Settings for filters with a <see cref="MonitoredSearch.Url"/> (section <c>Beryllium:Rest</c>).</summary>
public sealed class RestOptions
{
    /// <summary>
    /// Signing key shared with the receivers: <see cref="API.BerylliumSignature.SeedLength"/> base32 characters (A-Z, 2-7), or
    /// that seed encrypted with <c>Beryllium.exe --protect</c> (<c>cms:…</c>, recommended). Every POST carries an
    /// HMAC-SHA256 signature made with it (<see cref="Http.RequestSigner"/>). Required. Never logged.
    /// </summary>
    public string? Seed { get; set; }

    /// <summary>How long one POST may take before it counts as failed and is tried again.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Longest wait between two attempts to send the same event; the wait doubles from 1 second up to this.</summary>
    public int MaxRetryDelaySeconds { get; set; } = 300;
}

/// <summary>
/// Export of the <c>Beryllium</c> meter (<see cref="Diagnostics.BerylliumMetrics"/>) with OpenTelemetry (section
/// <c>Beryllium:Metrics</c>). The meter is always there for dotnet-counters and dotnet-monitor; these settings only
/// add a push to an OTLP endpoint (an OpenTelemetry Collector, or a backend that takes OTLP).
/// </summary>
public sealed class MetricsOptions
{
    /// <summary>Path an OTLP/HTTP collector takes metrics on; added when the endpoint has no path.</summary>
    public const string HttpMetricsPath = "/v1/metrics";

    /// <summary>Longest <see cref="ExportIntervalSeconds"/> accepted (one day).</summary>
    public const int MaxExportIntervalSeconds = 86_400;

    /// <summary>
    /// OTLP endpoint to push metrics to, e.g. <c>http://collector:4317</c> (gRPC) or <c>http://collector:4318</c> (HTTP;
    /// <c>/v1/metrics</c> is added when no path is given). Empty = no export. Headers such as an API key go in the
    /// standard <c>OTEL_EXPORTER_OTLP_HEADERS</c> environment variable, not here.
    /// </summary>
    public string? OtlpEndpoint { get; set; }

    /// <summary><c>Grpc</c> (default) or <c>HttpProtobuf</c>, either case. Read as text so a wrong value is reported
    /// with the other settings problems instead of failing the configuration binding.</summary>
    public string OtlpProtocol { get; set; } = "Grpc";

    /// <summary>How often metrics are pushed, 1 to <see cref="MaxExportIntervalSeconds"/>.</summary>
    public int ExportIntervalSeconds { get; set; } = 60;

    /// <summary>True for <c>HttpProtobuf</c>, false for <c>Grpc</c> (or a value <see cref="Problem"/> refuses).</summary>
    public bool UsesHttp => string.Equals(OtlpProtocol?.Trim(), "HttpProtobuf", StringComparison.OrdinalIgnoreCase);

    /// <summary>The endpoint the exporter is given: for HTTP, with <see cref="HttpMetricsPath"/> when it has no path.</summary>
    public Uri EffectiveEndpoint()
    {
        var uri = new Uri(OtlpEndpoint!.Trim());
        return UsesHttp && uri.AbsolutePath == "/" ? new Uri(uri, HttpMetricsPath) : uri;
    }

    /// <summary>Why the settings cannot be used, or null (also when no endpoint is set).</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(OtlpEndpoint))
        {
            return null;
        }

        if (!Uri.TryCreate(OtlpEndpoint.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return "OtlpEndpoint must be an absolute http:// or https:// URL.";
        }

        if (!UsesHttp && !string.Equals(OtlpProtocol?.Trim(), "Grpc", StringComparison.OrdinalIgnoreCase))
        {
            return $"OtlpProtocol must be Grpc or HttpProtobuf (it is \"{OtlpProtocol}\").";
        }

        if (ExportIntervalSeconds is < 1 or > MaxExportIntervalSeconds)
        {
            return $"ExportIntervalSeconds must be between 1 and {MaxExportIntervalSeconds} (it is {ExportIntervalSeconds}).";
        }

        return null;
    }
}