using Beryllium.Handlers;
using Beryllium.Ldap;

namespace Beryllium.Options
{
    public sealed class BerylliumOptions
    {
        public const string SectionName = "Beryllium";

        /// <summary>eDirectory LDAP server host name (must match the server certificate when using TLS).</summary>
        public string Host { get; set; } = "";

        /// <summary>LDAP port, 1 to 65535.</summary>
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

        /// <summary>
        /// The one account Beryllium writes to eDirectory as (config: <c>"WriterAccount": { "User": "&lt;dn&gt;", "Password":
        /// "&lt;protected password&gt;" }</c>). With a <c>Password</c>, the records handlers return are applied bound
        /// as it (write-back, see <see cref="Handlers.WriteBack"/>), over the connections of
        /// <see cref="LdapConnectionPool"/>; without one, records a handler returns are refused. Changes made by this
        /// account are reported to no filter (loopback prevention), so no handler reacts to a write-back, its own or
        /// another's. Not set = nothing skipped, no write-back.
        /// </summary>
        public Credentials? WriterAccount { get; set; }

        /// <summary>The DN of <see cref="WriterAccount"/>, or null.</summary>
        public string? WriterDn => this.WriterAccount?.Dn?.Trim();

        /// <summary>The writer account has a password, so Beryllium can bind as it to write back.</summary>
        public bool CanWriteBack => this.WriterDn is not null && !string.IsNullOrWhiteSpace(this.WriterAccount!.Password);

        /// <summary>Which certificates <c>Beryllium.exe --protect</c> encrypts passwords for. The service itself does not use it.</summary>
        public EncryptionOptions Encryption { get; set; } = new();

        /// <summary>Where handler assemblies are and how failed handler calls are retried (section <c>Beryllium:Handlers</c>).</summary>
        public HandlersOptions Handlers { get; set; } = new();

        /// <summary>Where the service's metrics go besides dotnet-counters (section <c>Beryllium:Metrics</c>).</summary>
        public MetricsOptions Metrics { get; set; } = new();

        /// <summary>The LDAP connections kept for <see cref="WriterAccount"/> to write back with (section <c>Beryllium:Pool</c>).</summary>
        public LdapPoolOptions Pool { get; set; } = new();

        /// <summary>Optional SHA-1 thumbprint to pin the server certificate (replaces normal chain validation).</summary>
        public string? TrustedCertificateThumbprint { get; set; }

        /// <summary>Accept any server certificate. For lab use only.</summary>
        public bool IgnoreCertificateErrors { get; set; }

        /// <summary>Longest wait for each step of opening a connection (TCP connect, TLS, bind), 1 to 3600.</summary>
        public int ConnectTimeoutSeconds { get; set; } = 30;

        /// <summary>Interval of the root DSE read that checks the event connection is alive, up to a day. 0 disables it.</summary>
        public int KeepAliveSeconds { get; set; } = 60;

        /// <summary>First wait before reconnecting after the event stream is lost, 1 to 86400; it doubles up to <see cref="MaxReconnectDelaySeconds"/>.</summary>
        public int ReconnectDelaySeconds { get; set; } = 5;

        /// <summary>Longest wait between reconnects, from <see cref="ReconnectDelaySeconds"/> to 86400.</summary>
        public int MaxReconnectDelaySeconds { get; set; } = 300;

        /// <summary>
        /// Why the connection settings cannot be used. A reconnect delay of 0 would retry a down server in a tight loop, and
        /// a timeout of 0 would fail every connection, so these stop the service at startup instead.
        /// </summary>
        public IEnumerable<string> ConnectionProblems()
        {
            if (this.Port is < 1 or > 65_535)
            {
                yield return $"{SectionName}:Port: {this.Port} is not between 1 and 65535.";
            }
            if (this.ConnectTimeoutSeconds is < 1 or > 3_600)
            {
                yield return $"{SectionName}:ConnectTimeoutSeconds: {this.ConnectTimeoutSeconds} is not between 1 and 3600.";
            }
            if (this.KeepAliveSeconds is < 0 or > 86_400)
            {
                yield return $"{SectionName}:KeepAliveSeconds: {this.KeepAliveSeconds} is not between 0 and 86400.";
            }
            if (this.ReconnectDelaySeconds is < 1 or > 86_400)
            {
                yield return $"{SectionName}:ReconnectDelaySeconds: {this.ReconnectDelaySeconds} is not between 1 and 86400.";
            }
            else if (this.MaxReconnectDelaySeconds < this.ReconnectDelaySeconds || this.MaxReconnectDelaySeconds > 86_400)
            {
                yield return $"{SectionName}:MaxReconnectDelaySeconds: {this.MaxReconnectDelaySeconds} is not between ReconnectDelaySeconds ({this.ReconnectDelaySeconds}) and 86400.";
            }
        }

        /// <summary>
        /// eDirectory event types to subscribe to: names from <see cref="EdirEventType"/> or raw numbers.
        /// Empty = <see cref="DefaultEventTypes"/>. (Defaults are not set on the property itself because the
        /// configuration binder appends configured items to existing collection values.)
        /// </summary>
        public EdirEventType[] EventTypes { get; set; } = [];

        public EdirEventType[] EffectiveEventTypes => this.EventTypes.Length > 0 ? this.EventTypes : DefaultEventTypes;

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

        public string[] EffectivePasswordAttributes => this.PasswordAttributes.Length > 0 ? this.PasswordAttributes : DefaultPasswordAttributes;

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
        /// Folder of pending.db, which holds the events of all filters. Empty = %ProgramData%\Beryllium\PendingEvents;
        /// a relative path is taken from the program folder.
        /// </summary>
        public string PendingEventsDirectory { get; set; } = "";

        /// <summary>
        /// Threads that check events against the filters' LDAP filters as they arrive, shared by all filters, 1 to
        /// <see cref="MonitoredSearch.MaxWorkers"/>. Each has one LDAP connection. An entry's events always go to the same
        /// thread, so they are checked in event order. Default 2.
        /// </summary>
        public int FilterCheckWorkers { get; set; } = 2;

        public string EffectivePendingEventsDirectory => string.IsNullOrWhiteSpace(this.PendingEventsDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Beryllium", "PendingEvents")
            : Path.GetFullPath(this.PendingEventsDirectory, AppContext.BaseDirectory);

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
        /// Unique name, used in logs and sent with each change. It also keys the filter's events in pending.db, so events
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
        /// Name of the assembly whose handler gets the filter's changes, without <c>.dll</c> (e.g. <c>Acme.Handlers</c>).
        /// Required. Loaded from <see cref="HandlersOptions.Path"/> (see <see cref="HandlerAssemblyLoader"/>); it has exactly
        /// one public class implementing <see cref="API.IDirectoryChangeHandler"/>. Filters may share an assembly; each gets
        /// its own instance.
        /// </summary>
        public string? Assembly { get; set; }

        /// <summary>
        /// Optional file that gets a copy of every log line about this filter: each change before the handler gets it, the
        /// handler's own log lines, retries, drops and write-back results. The main log keeps them too. A relative path is
        /// taken from <see cref="FileLoggingOptions.Directory"/>; environment variables are expanded. It rolls, is size-limited
        /// and kept like the main log, with the date inserted before the extension (<c>users-.log</c> gives
        /// <c>users-20261220.log</c>). Two filters can't share a file, and it can't be the main log
        /// (see <see cref="Logging.FileLogging.CreateLogger"/>).
        /// </summary>
        public string? TraceFile { get; set; }

        /// <summary>Most worker threads a filter may have (<see cref="Workers"/>).</summary>
        public const int MaxWorkers = 32;

        /// <summary>
        /// Worker threads (lanes) for this filter, 1 to <see cref="MaxWorkers"/>. Each event goes to the lane chosen by its
        /// entry's DN, so changes to one entry are still handled one at a time and in order, while different entries are
        /// handled in parallel. Workers only deliver changes; they hold no LDAP connection (the filter is checked earlier,
        /// see <see cref="BerylliumOptions.FilterCheckWorkers"/>). Default 1: strict event order.
        /// </summary>
        public int Workers { get; set; } = 1;

        /// <summary>
        /// Configuration errors in the handler assembly (checked with <paramref name="loader"/> in
        /// <paramref name="handlersPath"/>, and its constructor against <paramref name="services"/> when given), the LDAP
        /// filter and workers of the filter at <paramref name="index"/>. A filter that does not parse would fail the check
        /// of every event, so it stops the service instead.
        /// </summary>
        public IEnumerable<string> Problems(int index, HandlerAssemblyLoader loader, string handlersPath, IServiceProviderIsService? services = null,
            bool canRead = true)
        {
            string at = $"{BerylliumOptions.SectionName}:Filters:{index}";
            if (loader.Problem(handlersPath, this.Assembly) is { } why)
            {
                yield return $"{at}:Assembly (filter \"{this.Name}\"): {why}";
            }
            else if (services is not null && HandlerConstructor.Problem(loader.Resolve(handlersPath, this.Assembly), services, canRead) is { } constructor)
            {
                yield return $"{at}:Assembly (filter \"{this.Name}\"): {constructor}";
            }

            if (!string.IsNullOrWhiteSpace(this.BaseDn) && !DN.LooksLikeLdapDn(this.BaseDn))
            {
                yield return $"{at}:BaseDn (filter \"{this.Name}\"): \"{this.BaseDn}\" is not an LDAP DN (ou=unit,o=org).";
            }

            if (FilterProblem(this.Filter) is { } filter)
            {
                yield return $"{at}:Filter (filter \"{this.Name}\"): {filter}";
            }

            if (this.Workers is < 1 or > MaxWorkers)
            {
                yield return $"{at}:Workers (filter \"{this.Name}\"): {this.Workers} is not between 1 and {MaxWorkers}.";
            }
        }

        public override string ToString() => $"{this.Name} → {this.Assembly}";

        /// <summary>Why an LDAP filter does not parse (as the filter check would send it), or null. Empty matches everything.</summary>
        internal static string? FilterProblem(string? filter)
        {
            if (string.IsNullOrWhiteSpace(filter))
            {
                return null;
            }

            try
            {
                _ = new Novell.Directory.Ldap.Rfc2251.RfcFilter(filter);
                return null;
            }
            catch (Novell.Directory.Ldap.LdapException ex)
            {
                return $"\"{filter}\" is not a valid LDAP filter: {ex.LdapErrorMessage ?? ex.Message}";
            }
        }
    }

    /// <summary>
    /// Checks every Beryllium setting at startup. It fails when Host is missing, when there is no filter or a filter has
    /// no name or base DN, when filter names repeat or hold characters a file name cannot, when the monitor's credentials are half configured, its user is not an LDAP DN or its password does
    /// not decrypt on this computer, when the WriterAccount is not an LDAP DN or has a password that does not decrypt, when
    /// a filter's handler assembly is missing, does not load, has no single handler class or (with <paramref name="services"/>)
    /// no constructor the service can call, when a filter's base DN is not a DN, or when the connection, Handlers, Pool or
    /// Metrics settings are out of range. With <paramref name="configuration"/>, it also refuses keys in the Credentials and
    /// WriterAccount sections other than User and Password: a misspelt key binds nothing, so the account would quietly be
    /// anonymous, or the writer account would lose its password (no write-back) or its DN (no loopback prevention).
    /// <paramref name="loader"/> is the service's own, so the assemblies checked here are the ones the filters then use.
    /// </summary>
    public sealed class SettingsValidator(HandlerAssemblyLoader? loader = null, IServiceProviderIsService? services = null,
        Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : Microsoft.Extensions.Options.IValidateOptions<BerylliumOptions>
    {
        private static readonly string[] AccountKeys = [nameof(Credentials.User), nameof(Credentials.Password)];

        private readonly HandlerAssemblyLoader _loader = loader ?? new HandlerAssemblyLoader();

        public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, BerylliumOptions options)
        {
            List<string> problems =
            [
                .. FilterListProblems(options),
                .. options.ConnectionProblems(),
                .. this.UnknownAccountKeys(nameof(BerylliumOptions.Credentials)),
                .. this.UnknownAccountKeys(nameof(BerylliumOptions.WriterAccount)),
                .. options.Credentials?.Problems($"{BerylliumOptions.SectionName}:Credentials", "monitor account") ?? [],
                .. options.WriterAccount?.Problems($"{BerylliumOptions.SectionName}:WriterAccount", "writer account", passwordRequired: false) ?? [],
            ];
            if (options.Handlers.Problem() is { } handlers)
            {
                problems.Add($"{BerylliumOptions.SectionName}:Handlers: {handlers}");
            }
            problems.AddRange(options.Filters.SelectMany((f, i) => f.Problems(i, this._loader, options.Handlers.Path, services, options.CanWriteBack)));
            if (options.Metrics.Problem() is { } metrics)
            {
                problems.Add($"{BerylliumOptions.SectionName}:Metrics: {metrics}");
            }
            if (options.Pool.Problem() is { } pool)
            {
                problems.Add($"{BerylliumOptions.SectionName}:Pool: {pool}");
            }
            if (options.FilterCheckWorkers is < 1 or > MonitoredSearch.MaxWorkers)
            {
                problems.Add($"{BerylliumOptions.SectionName}:FilterCheckWorkers: {options.FilterCheckWorkers} is not between 1 and {MonitoredSearch.MaxWorkers}.");
            }
            return problems.Count == 0
                ? Microsoft.Extensions.Options.ValidateOptionsResult.Success
                : Microsoft.Extensions.Options.ValidateOptionsResult.Fail(problems);
        }

        /// <summary>The host and the filter list as a whole: at least one filter, each named and with a base DN, names unique and usable in file names.</summary>
        private static IEnumerable<string> FilterListProblems(BerylliumOptions options)
        {
            if (string.IsNullOrWhiteSpace(options.Host))
            {
                yield return $"{BerylliumOptions.SectionName}:Host is required.";
            }
            if (options.Filters.Count == 0)
            {
                yield return $"At least one entry in {BerylliumOptions.SectionName}:Filters is required.";
            }
            if (!options.Filters.All(static s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.BaseDn)))
            {
                yield return $"Every entry in {BerylliumOptions.SectionName}:Filters needs a Name and BaseDn.";
            }
            if (options.Filters.Select(static s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.Filters.Count)
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Filters must be unique.";
            }
            if (!options.Filters.All(static s => s.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0))
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Filters must not contain characters a file name cannot hold (\\ / : * ? \" < > |); they appear in logs, metrics and the --pending listing.";
            }
        }

        /// <summary>
        /// Keys of an account section other than User and Password, and an account given as one value instead of a
        /// section (<c>"WriterAccount": "cn=a1,o=sys"</c>): both bind to nothing, so the account would quietly be unset.
        /// </summary>
        private IEnumerable<string> UnknownAccountKeys(string account)
        {
            if (configuration?.GetSection($"{BerylliumOptions.SectionName}:{account}") is not { } section)
            {
                return [];
            }

            return string.IsNullOrEmpty(section.Value)
                ? section.GetChildren()
                    .Where(c => !AccountKeys.Contains(c.Key, StringComparer.OrdinalIgnoreCase))
                    .Select(c => $"{c.Path} is not a setting; an account has only User and Password.")
                : [$"{section.Path} is a value; an account is a section with User and Password."];
        }
    }

    /// <summary>
    /// The LDAP connections Beryllium keeps for the WriterAccount to write back with (section <c>Beryllium:Pool</c>, see
    /// <see cref="LdapConnectionPool"/>). Binding takes a TLS handshake and a bind per connection, so connections are
    /// reused across events instead of being opened and closed for every change written back.
    /// </summary>
    public sealed class LdapPoolOptions
    {
        /// <summary>Most connections the pool opens. It opens as many as all filters have workers together, up to this.</summary>
        public int MaxConnections { get; set; } = 8;

        /// <summary>Largest <see cref="MaxConnections"/>.</summary>
        public const int MaxMaxConnections = 64;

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
        /// connection forever; after this long the connection is closed and the operation tried again on a new one. Opening
        /// a connection (TLS handshake and bind) may take <see cref="BerylliumOptions.ConnectTimeoutSeconds"/> plus this.
        /// </summary>
        public int OperationTimeoutSeconds { get; set; } = 30;

        /// <summary>
        /// After eDirectory refuses an account's bind (wrong or expired password, account locked), write-back does not try
        /// that bind again for this long, so failed binds from every worker cannot trip intruder detection and lock the
        /// account. Until a bind has worked, binds go one at a time for the same reason. 0 = try on the next write-back.
        /// </summary>
        public int BindPauseSeconds { get; set; } = 300;

        /// <summary>Why the settings cannot be used, or null.</summary>
        public string? Problem()
        {
            if (this.MaxConnections is < 1 or > MaxMaxConnections)
            {
                return $"MaxConnections {this.MaxConnections} is not between 1 and {MaxMaxConnections}.";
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

    /// <summary>The filters' handler assemblies (section <c>Beryllium:Handlers</c>, see <see cref="HandlerAssemblyLoader"/>).</summary>
    public sealed class HandlersOptions
    {
        /// <summary>Longest <see cref="MaxRetryDelaySeconds"/> accepted (one day).</summary>
        public const int MaxMaxRetryDelaySeconds = 86_400;

        /// <summary>
        /// Folder of the handler assemblies, relative to the service's folder unless rooted; environment variables are
        /// expanded. A filter's <see cref="MonitoredSearch.Assembly"/> <c>X</c> is loaded from <c>X\X.dll</c> in it (a folder
        /// per handler, with its dependencies), or else from <c>X.dll</c>.
        /// </summary>
        public string Path { get; set; } = "Handlers";

        /// <summary>
        /// Longest wait between two calls for the same event after the handler failed transiently; the wait doubles from 1
        /// second up to this (also the cap for retrying write-back while eDirectory is down). 1 to
        /// <see cref="MaxMaxRetryDelaySeconds"/>.
        /// </summary>
        public int MaxRetryDelaySeconds { get; set; } = 300;

        /// <summary>What is wrong with these settings, or null.</summary>
        public string? Problem()
        {
            if (string.IsNullOrWhiteSpace(this.Path))
            {
                return "Path is empty; it names the folder of the handler assemblies.";
            }
            if (this.MaxRetryDelaySeconds is < 1 or > MaxMaxRetryDelaySeconds)
            {
                return $"MaxRetryDelaySeconds {this.MaxRetryDelaySeconds} is not between 1 and {MaxMaxRetryDelaySeconds}.";
            }
            return null;
        }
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
        public bool UsesHttp => string.Equals(this.OtlpProtocol?.Trim(), "HttpProtobuf", StringComparison.OrdinalIgnoreCase);

        /// <summary>The endpoint the exporter is given: for HTTP, with <see cref="HttpMetricsPath"/> when it has no path.</summary>
        public Uri EffectiveEndpoint()
        {
            Uri uri = new(this.OtlpEndpoint!.Trim());
            return this.UsesHttp && uri.AbsolutePath == "/" ? new Uri(uri, HttpMetricsPath) : uri;
        }

        /// <summary>Why the settings cannot be used, or null (also when no endpoint is set).</summary>
        public string? Problem()
        {
            if (string.IsNullOrWhiteSpace(this.OtlpEndpoint))
            {
                return null;
            }

            if (!Uri.TryCreate(this.OtlpEndpoint.Trim(), UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            {
                return "OtlpEndpoint must be an absolute http:// or https:// URL.";
            }

            if (!this.UsesHttp && !string.Equals(this.OtlpProtocol?.Trim(), "Grpc", StringComparison.OrdinalIgnoreCase))
            {
                return $"OtlpProtocol must be Grpc or HttpProtobuf (it is \"{this.OtlpProtocol}\").";
            }

            if (this.ExportIntervalSeconds is < 1 or > MaxExportIntervalSeconds)
            {
                return $"ExportIntervalSeconds must be between 1 and {MaxExportIntervalSeconds} (it is {this.ExportIntervalSeconds}).";
            }

            return null;
        }
    }
}