using Beryllium.Handlers;
using Beryllium.Ldap;

namespace Beryllium.Options
{
    /// <summary>
    /// One filter, an entry in Beryllium:Filters: a subtree to report on. eDirectory events are server-wide; only events
    /// for entries under <see cref="BaseDn"/> (per <see cref="Scope"/>) that match <see cref="LdapFilter"/> are reported.
    /// </summary>
    public sealed class FilterOptions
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
        /// "(objectClass=*)"); deletes and entries that can no longer be read are reported on scope alone. Its setting is
        /// <c>Filter</c>; the property says which kind of filter it is, since "filter" is also the whole entry.
        /// </summary>
        [ConfigurationKeyName("Filter")]
        public string LdapFilter { get; set; } = "(objectClass=*)";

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
        /// of every event, so it stops the service instead. With no <paramref name="handlersPath"/> the assembly is not
        /// looked for: the empty <c>Handlers:Path</c> is reported on its own, and looking in the service's folder instead
        /// would add a second, misleading error per filter.
        /// </summary>
        public IEnumerable<string> Problems(int index, HandlerAssemblyLoader loader, string handlersPath, IServiceProviderIsService? services = null,
            bool canRead = true)
        {
            string at = $"{BerylliumOptions.SectionName}:Filters:{index}";
            if (!string.IsNullOrWhiteSpace(handlersPath))
            {
                if (loader.Problem(handlersPath, this.Assembly) is { } assemblyProblem)
                {
                    yield return $"{at}:Assembly (filter \"{this.Name}\"): {assemblyProblem}";
                }
                else if (services is not null && HandlerConstructor.Problem(loader.Resolve(handlersPath, this.Assembly), services, canRead) is { } constructorProblem)
                {
                    yield return $"{at}:Assembly (filter \"{this.Name}\"): {constructorProblem}";
                }
            }

            if (!string.IsNullOrWhiteSpace(this.BaseDn) && !DN.LooksLikeLdapDn(this.BaseDn))
            {
                yield return $"{at}:BaseDn (filter \"{this.Name}\"): \"{this.BaseDn}\" is not an LDAP DN (ou=unit,o=org).";
            }

            if (FilterProblem(this.LdapFilter) is { } filterProblem)
            {
                yield return $"{at}:Filter (filter \"{this.Name}\"): {filterProblem}";
            }

            if (this.Workers is < 1 or > MaxWorkers)
            {
                yield return $"{at}:Workers (filter \"{this.Name}\"): {this.Workers} is not between 1 and {MaxWorkers}.";
            }
        }

        public override string ToString() => $"{this.Name} → {this.Assembly}";

        /// <summary>Why an LDAP filter does not parse (as the filter check would send it), or null. Empty matches everything.</summary>
        internal static string? FilterProblem(string? ldapFilter)
        {
            if (string.IsNullOrWhiteSpace(ldapFilter))
            {
                return null;
            }

            try
            {
                _ = new Novell.Directory.Ldap.Rfc2251.RfcFilter(ldapFilter);
                return null;
            }
            catch (Novell.Directory.Ldap.LdapException ex)
            {
                return $"\"{ldapFilter}\" is not a valid LDAP filter: {ex.LdapErrorMessage ?? ex.Message}";
            }
        }
    }
}