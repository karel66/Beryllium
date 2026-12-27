using Beryllium.Handlers;

namespace Beryllium.Options
{
    /// <summary>
    /// Checks every Beryllium setting at startup. It fails when Host is missing, when there is no driver or a driver has
    /// no name or base DN, when driver names repeat or hold characters a file name cannot, when the monitor's credentials are half configured, its user is not an LDAP DN or its password does
    /// not decrypt on this computer, when the WriterAccount is not an LDAP DN or has a password that does not decrypt, when
    /// a driver's handler assembly is missing or does not load, its handler class is missing, is no handler or (with <paramref name="services"/>)
    /// has no constructor the service can call, when a driver's base DN is not a DN its scope or change types are unknown, or its object classes or attributes can match nothing, when a PasswordAttributes or IgnoredAttributes name is blank or has spaces around it, when PendingEventsDirectory holds a character no path can, when the container of the ID policies is not a DN, or when the connection, Handlers, Pool or
    /// Metrics settings are out of range. With <paramref name="configuration"/>, it also refuses keys in the Credentials and
    /// WriterAccount sections other than User and Password: a misspelt key binds nothing, so the account would quietly be
    /// anonymous, or the writer account would lose its password (no write-back) or its DN (no loopback prevention). The
    /// same goes for the Handlers section, where the default would quietly be used. It also refuses a list given as one value, which binds nothing either, and drivers not numbered from 0 without gaps.
    /// <paramref name="loader"/> is the service's own, so the assemblies checked here are the ones the drivers then use.
    /// </summary>
    public sealed class SettingsValidator(HandlerAssemblyLoader? loader = null, IServiceProviderIsService? services = null,
        Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : Microsoft.Extensions.Options.IValidateOptions<BerylliumOptions>
    {
        private static readonly string[] AccountKeys = [nameof(Credentials.User), nameof(Credentials.Password)];
        private static readonly string[] FilterKeys = [nameof(FilterOptions.BaseDn), nameof(FilterOptions.ObjectClass), nameof(FilterOptions.Attributes)];
        private static readonly string[] RestKeys = [nameof(RestOptions.Target), nameof(RestOptions.ClientCertificateThumbprint), nameof(RestOptions.TrustedCertificateThumbprint)];
        private static readonly string[] HandlersKeys = [nameof(HandlersOptions.MaxRetryDelaySeconds)];

        private readonly HandlerAssemblyLoader _loader = loader ?? new HandlerAssemblyLoader();

        public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, BerylliumOptions options)
        {
            List<string> problems =
            [
                .. DriverListProblems(options),
                .. options.ConnectionProblems(),
                .. ListValues(),
                .. DriverKeys(),
                .. DriverSections(),
                .. UnknownKeys(nameof(BerylliumOptions.Credentials), AccountKeys, "an account"),
                .. UnknownKeys(nameof(BerylliumOptions.WriterAccount), AccountKeys, "an account"),
                .. UnknownKeys(nameof(BerylliumOptions.Handlers), HandlersKeys, "the section"),
                .. options.Credentials?.Problems($"{BerylliumOptions.SectionName}:Credentials", "monitor account") ?? [],
                .. options.WriterAccount?.Problems($"{BerylliumOptions.SectionName}:WriterAccount", "writer account", passwordRequired: false) ?? [],
            ];
            problems.AddRange(options.Handlers.Problems().Select(static p => $"{BerylliumOptions.SectionName}:Handlers: {p}"));
            problems.AddRange(options.Drivers.SelectMany((f, i) => f.Problems(i, this._loader, services, options.CanWriteBack, options.CanIssueIds)));
            problems.AddRange(options.IdPolicies.Problems().Select(static p => $"{BerylliumOptions.SectionName}:IdPolicies: {p}"));
            problems.AddRange(options.Metrics.Problems().Select(static p => $"{BerylliumOptions.SectionName}:Metrics: {p}"));
            problems.AddRange(options.Pool.Problems().Select(static p => $"{BerylliumOptions.SectionName}:Pool: {p}"));
            if (options.PasswordAttributes.Any(static a => string.IsNullOrWhiteSpace(a) || a.Trim() != a || BerylliumOptions.CanonicalAttribute(a).Length == 0))
            {
                problems.Add($"{BerylliumOptions.SectionName}:PasswordAttributes: names must not be blank or begin or end with spaces. " +
                    "Such a name matches no attribute, so the values of the one meant would be reported, logged and spooled.");
            }
            if (options.IgnoredAttributes.Any(static a => string.IsNullOrWhiteSpace(a) || a.Trim() != a))
            {
                problems.Add($"{BerylliumOptions.SectionName}:IgnoredAttributes: names must not be blank or begin or end with spaces; such a name matches no attribute.");
            }
            if (options.PendingEventsDirectory?.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                problems.Add($"{BerylliumOptions.SectionName}:PendingEventsDirectory holds a character a path cannot (such as |).");
            }
            return problems.Count == 0
                ? Microsoft.Extensions.Options.ValidateOptionsResult.Success
                : Microsoft.Extensions.Options.ValidateOptionsResult.Fail(problems);
        }

        /// <summary>The host and the driver list as a whole: at least one driver, each named and with a base DN, names unique and usable in file names.</summary>
        private static IEnumerable<string> DriverListProblems(BerylliumOptions options)
        {
            if (string.IsNullOrWhiteSpace(options.Host))
            {
                yield return $"{BerylliumOptions.SectionName}:Host is required.";
            }
            if (options.Drivers.Count == 0)
            {
                yield return $"At least one entry in {BerylliumOptions.SectionName}:Drivers is required.";
            }
            if (!options.Drivers.All(static f => !string.IsNullOrWhiteSpace(f.Name) && !string.IsNullOrWhiteSpace(f.Filter.BaseDn)))
            {
                yield return $"Every entry in {BerylliumOptions.SectionName}:Drivers needs a Name and a Filter with a BaseDn.";
            }
            if (options.Drivers.Any(static f => !string.IsNullOrWhiteSpace(f.Name) && f.Name.Trim() != f.Name))
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Drivers must not begin or end with spaces; they tag the log lines that go to the driver's trace file.";
            }
            if (options.Drivers.Select(static f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.Drivers.Count)
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Drivers must be unique.";
            }
            if (!options.Drivers.All(static f => f.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0))
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Drivers must not contain characters a file name cannot hold (\\ / : * ? \" < > |); they appear in logs, metrics and the --pending listing.";
            }
        }

        /// <summary>
        /// Lists given as one value (<c>"ObjectClass": "inetOrgPerson"</c>): it binds to nothing, so the driver would quietly
        /// report every class or attribute, or the service fall back to its default list.
        /// </summary>
        private IEnumerable<string> ListValues()
        {
            if (configuration?.GetSection(BerylliumOptions.SectionName) is not { } section)
            {
                return [];
            }
            IEnumerable<IConfigurationSection> drivers = section.GetSection(nameof(BerylliumOptions.Drivers)).GetChildren();
            IEnumerable<(IConfigurationSection List, string Of)> lists =
            [
                .. drivers.Select(static f => (f.GetSection($"{nameof(DriverOptions.Filter)}:{nameof(FilterOptions.ObjectClass)}"), "class names")),
                .. drivers.Select(static f => (f.GetSection($"{nameof(DriverOptions.Filter)}:{nameof(FilterOptions.Attributes)}"), "attribute names")),
                (section.GetSection(nameof(BerylliumOptions.IgnoredAttributes)), "attribute names"),
                (section.GetSection(nameof(BerylliumOptions.PasswordAttributes)), "attribute names"),
                (section.GetSection(nameof(BerylliumOptions.EventTypes)), "event types"),
            ];
            return lists.Where(static l => !string.IsNullOrEmpty(l.List.Value))
                .Select(static l => $"{l.List.Path} is a value; it is a list of {l.Of}, e.g. [ \"{l.List.Value}\" ].");
        }

        /// <summary>
        /// Drivers not numbered 0, 1, 2 and so on, as an environment variable can name them (<c>Beryllium__Drivers__5__Name</c>).
        /// They bind by position, so the trace file and the handler's own settings would be looked for under another number.
        /// </summary>
        private IEnumerable<string> DriverKeys()
        {
            string[] keys = [.. configuration?.GetSection($"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Drivers)}").GetChildren().Select(static f => f.Key) ?? []];
            if (keys.Select(static (key, i) => key == i.ToString(System.Globalization.CultureInfo.InvariantCulture)).All(static inPlace => inPlace))
            {
                return [];
            }
            return [$"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Drivers)} has the keys {string.Join(", ", keys)}; drivers are numbered 0, 1, 2 and so on, without gaps."];
        }

        /// <summary>
        /// Keys of a driver's Filter and Rest sections that are none of their settings, and those of Filter given beside the
        /// section instead of in it. None binds, so the driver would quietly report every class or attribute, or call its web
        /// service without its certificate.
        /// </summary>
        private IEnumerable<string> DriverSections()
        {
            string list = nameof(BerylliumOptions.Drivers), filter = nameof(DriverOptions.Filter);
            foreach (IConfigurationSection driver in configuration?.GetSection($"{BerylliumOptions.SectionName}:{list}").GetChildren() ?? [])
            {
                foreach (string problem in UnknownKeys($"{list}:{driver.Key}:{filter}", FilterKeys, "the section")
                    .Concat(UnknownKeys($"{list}:{driver.Key}:{nameof(DriverOptions.Rest)}", RestKeys, "the section")))
                {
                    yield return problem;
                }
                foreach (string key in FilterKeys.Where(key => driver.GetSection(key).Exists()))
                {
                    yield return $"{driver.Path}:{key} belongs in the driver's {filter} section: {driver.Path}:{filter}:{key}.";
                }
            }
        }

        /// <summary>
        /// Keys of a section other than <paramref name="known"/>, and a section given as one value
        /// (<c>"WriterAccount": "cn=a1,o=sys"</c>): both bind to nothing, so an account would quietly be unset, or a
        /// setting keep its default. <paramref name="what"/> names the section in the message.
        /// </summary>
        private IEnumerable<string> UnknownKeys(string name, string[] known, string what)
        {
            if (configuration?.GetSection($"{BerylliumOptions.SectionName}:{name}") is not { } section)
            {
                return [];
            }
            if (!string.IsNullOrEmpty(section.Value))
            {
                return [$"{section.Path} is a value; {(what == "the section" ? "it" : what)} is a section with {string.Join(" and ", known)}."];
            }
            return section.GetChildren()
                .Where(c => !known.Contains(c.Key, StringComparer.OrdinalIgnoreCase))
                .Select(c => $"{c.Path} is not a setting; {what} has only {string.Join(" and ", known)}.");
        }
    }
}