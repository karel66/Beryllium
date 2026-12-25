using Beryllium.Handlers;
using Beryllium.Ldap;

namespace Beryllium.Options
{
    /// <summary>
    /// One filter, an entry in Beryllium:Filters: a subtree to report on. eDirectory events are server-wide; only events
    /// for entries under <see cref="BaseDn"/> (per <see cref="Scope"/>) of the classes in <see cref="ObjectClass"/> are reported.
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
        /// Object classes to report on, as the event names the entry's class: one LDAP class name, its own structural class
        /// (<c>inetOrgPerson</c>), never a superclass, so <c>Person</c> does not match an inetOrgPerson. Compared ignoring
        /// case. Empty = every class. eDirectory's ChangePassword event names no class, so a filter with classes reports no
        /// password changes. The first events of a new entry name none either; they wait for one that does
        /// (<see cref="Beryllium.Monitoring.UnnamedClassHold"/>).
        /// </summary>
        public List<string> ObjectClass { get; set; } = [];

        /// <summary>Attributes to monitor. Empty = all user attributes.</summary>
        public List<string> Attributes { get; set; } = [];

        public ChangeTypes ChangeTypes { get; set; } = ChangeTypes.All;

        /// <summary>
        /// Full path of the assembly file with the filter's handler (e.g. <c>C:\Services\Handlers\Acme.Handlers.dll</c>).
        /// Required. Environment variables are expanded; a relative path is refused. The handler's own dependencies are next
        /// to it (see <see cref="HandlerLoadContext"/>). Filters may share an assembly.
        /// </summary>
        public string? HandlerAssembly { get; set; }

        /// <summary>
        /// Full name, with the namespace, of the class in <see cref="HandlerAssembly"/> that gets the filter's changes (e.g.
        /// <c>Acme.Handlers.UserHandler</c>). Required. A public class implementing
        /// <see cref="API.IDirectoryChangeHandler"/>. Filters may share a class; each gets its own instance.
        /// </summary>
        public string? HandlerClass { get; set; }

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
        /// handled in parallel. Workers only deliver changes; they hold no LDAP connection. Default 1: strict
        /// event order.
        /// </summary>
        public int Workers { get; set; } = 1;

        /// <summary>This filter with another handler, for a resume, which changes nothing else of a filter.</summary>
        internal FilterOptions WithHandler(string? assembly, string? handlerClass)
        {
            FilterOptions copy = (FilterOptions)MemberwiseClone();
            copy.HandlerAssembly = assembly;
            copy.HandlerClass = handlerClass;
            return copy;
        }

        /// <summary>
        /// Configuration errors in the handler's assembly and class (checked with <paramref name="loader"/>, and the
        /// class's constructor against <paramref name="services"/> when given), the base DN, object classes and workers of
        /// the filter at <paramref name="index"/>.
        /// </summary>
        public IEnumerable<string> Problems(int index, HandlerAssemblyLoader loader, IServiceProviderIsService? services = null, bool canRead = true,
            bool canIssueIds = true)
        {
            string at = $"{BerylliumOptions.SectionName}:Filters:{index}";
            bool hasAssembly = !string.IsNullOrWhiteSpace(this.HandlerAssembly), hasClass = !string.IsNullOrWhiteSpace(this.HandlerClass);
            if (!hasAssembly)
            {
                yield return $"{at}:HandlerAssembly (filter \"{this.Name}\"): it is required (the full path of the .dll file with the filter's handler).";
            }
            if (!hasClass)
            {
                yield return $"{at}:HandlerClass (filter \"{this.Name}\"): it is required (the full name of the class that gets the filter's changes).";
            }
            if (hasAssembly)
            {
                if (loader.Problem(this.HandlerAssembly, this.HandlerClass) is (string setting, string text))
                {
                    // Without a class, only the assembly can have a problem that is not reported yet.
                    if (hasClass || setting == nameof(this.HandlerAssembly))
                    {
                        yield return $"{at}:{setting} (filter \"{this.Name}\"): {text}";
                    }
                }
                else if (services is not null && HandlerConstructor.Problem(loader.Resolve(this.HandlerAssembly, this.HandlerClass), services, canRead, canIssueIds) is { } constructorProblem)
                {
                    yield return $"{at}:HandlerClass (filter \"{this.Name}\"): {constructorProblem}";
                }
            }

            if (!string.IsNullOrWhiteSpace(this.BaseDn) && !DN.LooksLikeLdapDn(this.BaseDn))
            {
                yield return $"{at}:BaseDn (filter \"{this.Name}\"): \"{this.BaseDn}\" is not an LDAP DN (ou=unit,o=org).";
            }

            if (!Enum.IsDefined(this.Scope))
            {
                yield return $"{at}:Scope (filter \"{this.Name}\"): {this.Scope} is not one of {string.Join(", ", Enum.GetNames<SearchScope>())}.";
            }
            if (this.ChangeTypes == 0 || (this.ChangeTypes & ~ChangeTypes.All) != 0)
            {
                yield return $"{at}:ChangeTypes (filter \"{this.Name}\"): {this.ChangeTypes} is not one or more of {string.Join(", ", Enum.GetNames<ChangeTypes>())}.";
            }
            if (this.Attributes.Any(static a => string.IsNullOrWhiteSpace(a) || a.Trim() != a))
            {
                yield return $"{at}:Attributes (filter \"{this.Name}\"): names must not be blank or begin or end with spaces; such a name matches no attribute.";
            }
            if (this.ObjectClass.Any(static c => string.IsNullOrWhiteSpace(c) || c.Trim() != c))
            {
                yield return $"{at}:ObjectClass (filter \"{this.Name}\"): names must not be blank or begin or end with spaces; such a name matches no entry.";
            }
            if (this.ObjectClass.Count > 0 && this.ChangeTypes == ChangeTypes.PasswordChange)
            {
                yield return $"{at}:ObjectClass (filter \"{this.Name}\"): a filter for password changes only cannot have one. " +
                    "eDirectory does not name the class of the entry in a password change, so nothing would be reported.";
            }

            if (this.Workers is < 1 or > MaxWorkers)
            {
                yield return $"{at}:Workers (filter \"{this.Name}\"): {this.Workers} is not between 1 and {MaxWorkers}.";
            }
        }

        public override string ToString() => $"{this.Name} → {this.HandlerClass}";
    }
}