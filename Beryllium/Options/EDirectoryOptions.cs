using Beryllium.Ldap;

namespace Beryllium.Options;

public sealed class EDirectoryOptions
{
    public const string SectionName = "EDirectory";

    /// <summary>eDirectory LDAP server host name (must match the server certificate when using TLS).</summary>
    public string Host { get; set; } = "";

    public int Port { get; set; } = 636;

    /// <summary>LDAPS (port 636).</summary>
    public bool UseSsl { get; set; } = true;

    /// <summary>StartTLS on a plain port (389). Ignored when <see cref="UseSsl"/> is true.</summary>
    public bool UseStartTls { get; set; }

    /// <summary>Allow a simple bind over an unencrypted connection. Never enable in production.</summary>
    public bool AllowCleartextBind { get; set; }

    /// <summary>Full DN of the bind account. Event monitoring needs an administrative account.</summary>
    public string? BindDn { get; set; }

    public string? BindPassword { get; set; }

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

    public string EffectivePendingEventsDirectory => string.IsNullOrWhiteSpace(PendingEventsDirectory)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Beryllium", "PendingEvents")
        : Path.GetFullPath(PendingEventsDirectory, AppContext.BaseDirectory);

    /// <summary>The parts of the tree to report on (config key EDirectory:Filters).</summary>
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
    /// <summary>Unique name, used in logs and as the key of its entries in the cache.</summary>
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
    /// The account this filter's handler writes to eDirectory with (full LDAP DN). Changes made by it are not
    /// reported to this filter, so the handler never reacts to its own writes (loopback prevention). Other
    /// filters still see them. Empty = no account, nothing skipped.
    /// </summary>
    public string? ServiceAccountDn { get; set; }

    /// <summary>
    /// Password of <see cref="ServiceAccountDn"/>, for the handler to bind with. Don't store it in appsettings.json:
    /// set it as an environment variable (EDirectory__Filters__&lt;index&gt;__ServiceAccountPassword) or a user secret.
    /// </summary>
    public string? ServiceAccountPassword { get; set; }

    public bool HasServiceAccount => !string.IsNullOrWhiteSpace(ServiceAccountDn);

    /// <summary>Configuration errors in the service account of the filter at <paramref name="index"/>.</summary>
    public IEnumerable<string> ServiceAccountProblems(int index)
    {
        string at = $"EDirectory:Filters:{index} (\"{Name}\")";
        bool dn = HasServiceAccount, password = !string.IsNullOrEmpty(ServiceAccountPassword);
        if (dn && !password)
            yield return $"{at} has a ServiceAccountDn but no ServiceAccountPassword. Set EDirectory__Filters__{index}__ServiceAccountPassword.";
        if (password && !dn)
            yield return $"{at} has a ServiceAccountPassword but no ServiceAccountDn.";
        if (dn && !Monitoring.DN.LooksLikeLdapDn(ServiceAccountDn!))
            yield return $"{at}: ServiceAccountDn \"{ServiceAccountDn}\" is not an LDAP DN (cn=name,ou=unit,o=org).";
    }

    /// <summary>Never shows the password.</summary>
    public override string ToString() => HasServiceAccount ? $"{Name} (service account {ServiceAccountDn})" : Name;
}

/// <summary>Fails startup when a filter's service account is half configured or its DN is not an LDAP DN.</summary>
public sealed class FilterServiceAccountValidator : Microsoft.Extensions.Options.IValidateOptions<EDirectoryOptions>
{
    public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, EDirectoryOptions options)
    {
        var problems = options.Filters.SelectMany((f, i) => f.ServiceAccountProblems(i)).ToList();
        return problems.Count == 0
            ? Microsoft.Extensions.Options.ValidateOptionsResult.Success
            : Microsoft.Extensions.Options.ValidateOptionsResult.Fail(problems);
    }
}
