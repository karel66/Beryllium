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
        public string? WriterDn => this.WriterAccount?.Dn;

        /// <summary>The writer account has a password, so Beryllium can bind as it to write back.</summary>
        public bool CanWriteBack => this.WriterDn is not null && !string.IsNullOrWhiteSpace(this.WriterAccount!.Password);

        /// <summary>Handlers can get IDs: there is a container of policies, and an account to update them as.</summary>
        public bool CanIssueIds => this.CanWriteBack && !string.IsNullOrWhiteSpace(this.IdPolicies.ContainerDn);

        /// <summary>Which certificates <c>Beryllium.exe --protect</c> encrypts passwords for. The service itself does not use it.</summary>
        public EncryptionOptions Encryption { get; set; } = new();

        /// <summary>How failed handler calls are retried (section <c>Beryllium:Handlers</c>).</summary>
        public HandlersOptions Handlers { get; set; } = new();

        /// <summary>Where the policies are that handlers get IDs from (section <c>Beryllium:IdPolicies</c>).</summary>
        public IdPolicyOptions IdPolicies { get; set; } = new();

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
        /// Why the connection settings cannot be used. A bind over an unencrypted connection is refused each time, and a
        /// thumbprint that is none matches no certificate, so both would fail every connection. A reconnect delay of 0 would retry a down server in a tight loop, and
        /// a timeout of 0 would fail every connection, so these stop the service at startup instead.
        /// </summary>
        public IEnumerable<string> ConnectionProblems()
        {
            if (this.Port is < 1 or > 65_535)
            {
                yield return $"{SectionName}:Port: {this.Port} is not between 1 and 65535.";
            }
            if (!this.UseSsl && !this.UseStartTls && !this.AllowCleartextBind && (this.Credentials?.Dn is not null || this.CanWriteBack))
            {
                yield return $"{SectionName}:UseSsl and {SectionName}:UseStartTls are both off, so passwords would be sent unencrypted. " +
                    "Turn one on (AllowCleartextBind allows it anyway, for a lab only).";
            }
            if (!string.IsNullOrWhiteSpace(this.TrustedCertificateThumbprint) && ProtectedPassword.NormalizeThumbprint(this.TrustedCertificateThumbprint) is null)
            {
                yield return $"{SectionName}:TrustedCertificateThumbprint: \"{this.TrustedCertificateThumbprint}\" is not a SHA-1 thumbprint (40 hex digits).";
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

        /// <summary>
        /// Attributes whose changes are ignored (case-insensitive). Empty = <see cref="DefaultIgnoredAttributes"/>; a list
        /// replaces them.
        /// </summary>
        public List<string> IgnoredAttributes { get; set; } = [];

        public IReadOnlyList<string> EffectiveIgnoredAttributes => this.IgnoredAttributes.Count > 0 ? this.IgnoredAttributes : DefaultIgnoredAttributes;

        /// <summary>Bookkeeping that changes with every other change or login.</summary>
        public static readonly string[] DefaultIgnoredAttributes = ["modifyTimestamp", "modifiersName", "loginTime", "lastLoginTime"];

        /// <summary>
        /// Value events on these attributes are never reported (password changes are reported from the ChangePassword event).
        /// </summary>
        /// <remarks>Empty = <see cref="DefaultPasswordAttributes"/>.</remarks>
        public string[] PasswordAttributes { get; set; } = [];

        public string[] EffectivePasswordAttributes => this.PasswordAttributes.Length > 0 ? this.PasswordAttributes : DefaultPasswordAttributes;

        /// <summary>userPassword's OID (RFC 4519), which an event, record or read may name in its place.</summary>
        private const string UserPasswordOid = "2.5.4.35";

        /// <summary>
        /// The attribute name without options (<c>;binary</c>) or spaces before them, and with <c>2.5.4.35</c> mapped to
        /// <c>userPassword</c>, so password-attribute checks match every way LDAP or eDirectory can name an attribute.
        /// </summary>
        internal static string CanonicalAttribute(string attribute)
        {
            int semicolon = attribute.IndexOf(';');
            string name = (semicolon < 0 ? attribute : attribute[..semicolon]).Trim();
            return name == UserPasswordOid ? "userPassword" : name;
        }

        /// <summary>The password attributes by their canonical names (<see cref="CanonicalAttribute"/>).</summary>
        internal HashSet<string> PasswordAttributeSet() =>
            this.EffectivePasswordAttributes.Select(CanonicalAttribute).ToHashSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Whether <paramref name="attribute"/>, as an event, record or read names it, is one of
        /// <see cref="EffectivePasswordAttributes"/>: case-insensitive, without its options (<c>userPassword;binary</c>)
        /// and spaces before them, which an attribute name may have, and with userPassword also matched by its OID.
        /// A name missed here would have its values reported, spooled or returned.
        /// </summary>
        public bool IsPasswordAttribute(string attribute)
        {
            string name = CanonicalAttribute(attribute);
            return this.EffectivePasswordAttributes.Any(a => string.Equals(CanonicalAttribute(a), name, StringComparison.OrdinalIgnoreCase));
        }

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
        /// a relative path is taken from the program folder. Environment variables are expanded.
        /// </summary>
        public string PendingEventsDirectory { get; set; } = "";

        public string EffectivePendingEventsDirectory => string.IsNullOrWhiteSpace(this.PendingEventsDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Beryllium", "PendingEvents")
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(this.PendingEventsDirectory.Trim()), AppContext.BaseDirectory);

        /// <summary>
        /// <see cref="EffectivePendingEventsDirectory"/> from the settings, for the commands. Reads that setting only: another
        /// one that is wrong is for the service to report.
        /// </summary>
        /// <exception cref="ArgumentException">The setting cannot be a path.</exception>
        internal static string PendingEventsDirectoryOf(IConfiguration configuration)
        {
            string? setting = configuration.GetSection(SectionName)[nameof(PendingEventsDirectory)];
            return new BerylliumOptions { PendingEventsDirectory = setting ?? "" }.EffectivePendingEventsDirectory;
        }

        /// <summary>The parts of the tree to report on, each with its handler (config key Beryllium:Drivers).</summary>
        public List<DriverOptions> Drivers { get; set; } = [];
    }
}