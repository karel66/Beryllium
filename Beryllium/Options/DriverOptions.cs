using Beryllium.Handlers;
using Beryllium.Ldap;

namespace Beryllium.Options
{
    /// <summary>
    /// One driver, an entry in Beryllium:Drivers: the changes to report (<see cref="Filter"/>, <see cref="Scope"/>,
    /// <see cref="ChangeTypes"/>) and the handler that gets them. eDirectory events are server-wide; only those the driver
    /// takes are reported to it.
    /// </summary>
    public sealed class DriverOptions
    {
        /// <summary>
        /// Unique name, used in logs and sent with each change. It also keys the driver's events in pending.db, so events
        /// still queued under an old name are not handled after a rename.
        /// </summary>
        public string Name { get; set; } = "";

        /// <summary>Which entries and attributes the driver reports on.</summary>
        public FilterOptions Filter { get; set; } = new();

        /// <summary>How far below <see cref="FilterOptions.BaseDn"/> the entries may be.</summary>
        public SearchScope Scope { get; set; } = SearchScope.Subtree;

        public ChangeTypes ChangeTypes { get; set; } = ChangeTypes.All;

        /// <summary>
        /// Full path of the assembly file with the driver's handler (e.g. <c>C:\Services\Handlers\Acme.Handlers.dll</c>).
        /// Required. Environment variables are expanded; a relative path is refused. The handler's own dependencies are next
        /// to it (see <see cref="HandlerLoadContext"/>). Drivers may share an assembly.
        /// </summary>
        public string? HandlerAssembly { get; set; }

        /// <summary>
        /// Full name, with the namespace, of the class in <see cref="HandlerAssembly"/> that gets the driver's changes (e.g.
        /// <c>Acme.Handlers.UserHandler</c>). Required. A public class implementing
        /// <see cref="API.IDirectoryChangeHandler"/>. Drivers may share a class; each gets its own instance.
        /// </summary>
        public string? HandlerClass { get; set; }

        /// <summary>The web service the driver's handler calls, for one that calls any. Null = there is no such section.</summary>
        public RestOptions? Rest { get; set; }

        /// <summary>
        /// Optional file that gets a copy of every log line about this driver: each change before the handler gets it, the
        /// handler's own log lines, retries, drops and write-back results. The main log keeps them too. A relative path is
        /// taken from <see cref="FileLoggingOptions.Directory"/>; environment variables are expanded. It rolls, is size-limited
        /// and kept like the main log, with the date inserted before the extension (<c>users-.log</c> gives
        /// <c>users-20261220.log</c>). Two drivers can't share a file, and it can't be the main log
        /// (see <see cref="Logging.FileLogging.CreateLogger"/>).
        /// </summary>
        public string? TraceFile { get; set; }

        /// <summary>Most worker threads a driver may have (<see cref="Workers"/>).</summary>
        public const int MaxWorkers = 32;

        /// <summary>
        /// Worker threads (lanes) for this driver, 1 to <see cref="MaxWorkers"/>. Each event goes to the lane chosen by its
        /// entry's DN, so changes to one entry are still handled one at a time and in order, while different entries are
        /// handled in parallel. Workers only deliver changes; they hold no LDAP connection. Default 1: strict
        /// event order.
        /// </summary>
        public int Workers { get; set; } = 1;

        /// <summary>This driver with the handler, and the web service it calls, of <paramref name="now"/>, for a resume, which changes nothing else of a driver.</summary>
        internal DriverOptions WithHandlerOf(DriverOptions now)
        {
            DriverOptions copy = (DriverOptions)MemberwiseClone();
            copy.HandlerAssembly = now.HandlerAssembly;
            copy.HandlerClass = now.HandlerClass;
            copy.Rest = now.Rest;
            return copy;
        }

        /// <summary>
        /// Configuration errors in the handler's assembly and class (checked with <paramref name="loader"/>, and the
        /// class's constructor against <paramref name="services"/> when given), the base DN, object classes, workers and web service of
        /// the driver at <paramref name="index"/>.
        /// </summary>
        public IEnumerable<string> Problems(int index, HandlerAssemblyLoader loader, IServiceProviderIsService? services = null, bool canRead = true,
            bool canIssueIds = true)
        {
            string at = $"{BerylliumOptions.SectionName}:Drivers:{index}";
            bool hasAssembly = !string.IsNullOrWhiteSpace(this.HandlerAssembly), hasClass = !string.IsNullOrWhiteSpace(this.HandlerClass);
            if (!hasAssembly)
            {
                yield return $"{at}:HandlerAssembly (driver \"{this.Name}\"): it is required (the full path of the .dll file with the driver's handler).";
            }
            if (!hasClass)
            {
                yield return $"{at}:HandlerClass (driver \"{this.Name}\"): it is required (the full name of the class that gets the driver's changes).";
            }
            if (hasAssembly)
            {
                if (loader.Problem(this.HandlerAssembly, this.HandlerClass) is (string setting, string text))
                {
                    // Without a class, only the assembly can have a problem that is not reported yet.
                    if (hasClass || setting == nameof(this.HandlerAssembly))
                    {
                        yield return $"{at}:{setting} (driver \"{this.Name}\"): {text}";
                    }
                }
                else if (services is not null && HandlerConstructor.Problem(loader.Resolve(this.HandlerAssembly, this.HandlerClass), services, canRead, canIssueIds) is { } constructorProblem)
                {
                    yield return $"{at}:HandlerClass (driver \"{this.Name}\"): {constructorProblem}";
                }
            }

            if (!string.IsNullOrWhiteSpace(this.Filter.BaseDn) && !DN.LooksLikeLdapDn(this.Filter.BaseDn))
            {
                yield return $"{at}:Filter:BaseDn (driver \"{this.Name}\"): \"{this.Filter.BaseDn}\" is not an LDAP DN (ou=unit,o=org).";
            }

            if (!Enum.IsDefined(this.Scope))
            {
                yield return $"{at}:Scope (driver \"{this.Name}\"): {this.Scope} is not one of {string.Join(", ", Enum.GetNames<SearchScope>())}.";
            }
            if (this.ChangeTypes == 0 || (this.ChangeTypes & ~ChangeTypes.All) != 0)
            {
                yield return $"{at}:ChangeTypes (driver \"{this.Name}\"): {this.ChangeTypes} is not one or more of {string.Join(", ", Enum.GetNames<ChangeTypes>())}.";
            }
            if (this.Filter.Attributes.Any(static a => string.IsNullOrWhiteSpace(a) || a.Trim() != a))
            {
                yield return $"{at}:Filter:Attributes (driver \"{this.Name}\"): names must not be blank or begin or end with spaces; such a name matches no attribute.";
            }
            if (this.Filter.ObjectClass.Any(static c => string.IsNullOrWhiteSpace(c) || c.Trim() != c))
            {
                yield return $"{at}:Filter:ObjectClass (driver \"{this.Name}\"): names must not be blank or begin or end with spaces; such a name matches no entry.";
            }
            if (this.Filter.ObjectClass.Count > 0 && this.ChangeTypes == ChangeTypes.PasswordChange)
            {
                yield return $"{at}:Filter:ObjectClass (driver \"{this.Name}\"): a driver for password changes only cannot have one. " +
                    "eDirectory does not name the class of the entry in a password change, so nothing would be reported.";
            }

            if (this.Workers is < 1 or > MaxWorkers)
            {
                yield return $"{at}:Workers (driver \"{this.Name}\"): {this.Workers} is not between 1 and {MaxWorkers}.";
            }
            foreach (string problem in this.Rest?.Problems() ?? [])
            {
                yield return $"{at}:Rest:{problem} (driver \"{this.Name}\")";
            }
        }

        public override string ToString() => $"{this.Name} → {this.HandlerClass}";
    }
}