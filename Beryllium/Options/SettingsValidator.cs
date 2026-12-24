using Beryllium.Handlers;

namespace Beryllium.Options
{
    /// <summary>
    /// Checks every Beryllium setting at startup. It fails when Host is missing, when there is no filter or a filter has
    /// no name or base DN, when filter names repeat or hold characters a file name cannot, when the monitor's credentials are half configured, its user is not an LDAP DN or its password does
    /// not decrypt on this computer, when the WriterAccount is not an LDAP DN or has a password that does not decrypt, when
    /// a filter's handler assembly is missing or does not load, its handler class is missing, is no handler or (with <paramref name="services"/>)
    /// has no constructor the service can call, when a filter's base DN is not a DN its scope or change types are unknown, or its object classes or attributes can match nothing, when a PasswordAttributes or IgnoredAttributes name is blank or has spaces around it, when PendingEventsDirectory holds a character no path can, when the container of the ID policies is not a DN, or when the connection, Handlers, Pool or
    /// Metrics settings are out of range. With <paramref name="configuration"/>, it also refuses keys in the Credentials and
    /// WriterAccount sections other than User and Password: a misspelt key binds nothing, so the account would quietly be
    /// anonymous, or the writer account would lose its password (no write-back) or its DN (no loopback prevention). The
    /// same goes for the Handlers section, where the default would quietly be used. It also refuses a list given as one value, which binds nothing either, and filters not numbered from 0 without gaps.
    /// <paramref name="loader"/> is the service's own, so the assemblies checked here are the ones the filters then use.
    /// </summary>
    public sealed class SettingsValidator(HandlerAssemblyLoader? loader = null, IServiceProviderIsService? services = null,
        Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : Microsoft.Extensions.Options.IValidateOptions<BerylliumOptions>
    {
        private static readonly string[] AccountKeys = [nameof(Credentials.User), nameof(Credentials.Password)];
        private static readonly string[] HandlersKeys = [nameof(HandlersOptions.MaxRetryDelaySeconds)];

        private readonly HandlerAssemblyLoader _loader = loader ?? new HandlerAssemblyLoader();

        public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, BerylliumOptions options)
        {
            List<string> problems =
            [
                .. FilterListProblems(options),
                .. options.ConnectionProblems(),
                .. ListValues(),
                .. FilterKeys(),
                .. UnknownKeys(nameof(BerylliumOptions.Credentials), AccountKeys, "an account"),
                .. UnknownKeys(nameof(BerylliumOptions.WriterAccount), AccountKeys, "an account"),
                .. UnknownKeys(nameof(BerylliumOptions.Handlers), HandlersKeys, "the section"),
                .. options.Credentials?.Problems($"{BerylliumOptions.SectionName}:Credentials", "monitor account") ?? [],
                .. options.WriterAccount?.Problems($"{BerylliumOptions.SectionName}:WriterAccount", "writer account", passwordRequired: false) ?? [],
            ];
            problems.AddRange(options.Handlers.Problems().Select(static p => $"{BerylliumOptions.SectionName}:Handlers: {p}"));
            problems.AddRange(options.Filters.SelectMany((f, i) => f.Problems(i, this._loader, services, options.CanWriteBack, options.CanIssueIds)));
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
            if (!options.Filters.All(static f => !string.IsNullOrWhiteSpace(f.Name) && !string.IsNullOrWhiteSpace(f.BaseDn)))
            {
                yield return $"Every entry in {BerylliumOptions.SectionName}:Filters needs a Name and BaseDn.";
            }
            if (options.Filters.Any(static f => !string.IsNullOrWhiteSpace(f.Name) && f.Name.Trim() != f.Name))
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Filters must not begin or end with spaces; they tag the log lines that go to the filter's trace file.";
            }
            if (options.Filters.Select(static f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.Filters.Count)
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Filters must be unique.";
            }
            if (!options.Filters.All(static f => f.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0))
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Filters must not contain characters a file name cannot hold (\\ / : * ? \" < > |); they appear in logs, metrics and the --pending listing.";
            }
        }

        /// <summary>
        /// Lists given as one value (<c>"ObjectClass": "inetOrgPerson"</c>): it binds to nothing, so the filter would quietly
        /// report every class or attribute, or the service fall back to its default list.
        /// </summary>
        private IEnumerable<string> ListValues()
        {
            if (configuration?.GetSection(BerylliumOptions.SectionName) is not { } section)
            {
                return [];
            }
            IEnumerable<IConfigurationSection> filters = section.GetSection(nameof(BerylliumOptions.Filters)).GetChildren();
            IEnumerable<(IConfigurationSection List, string Of)> lists =
            [
                .. filters.Select(static f => (f.GetSection(nameof(FilterOptions.ObjectClass)), "class names")),
                .. filters.Select(static f => (f.GetSection(nameof(FilterOptions.Attributes)), "attribute names")),
                (section.GetSection(nameof(BerylliumOptions.IgnoredAttributes)), "attribute names"),
                (section.GetSection(nameof(BerylliumOptions.PasswordAttributes)), "attribute names"),
                (section.GetSection(nameof(BerylliumOptions.EventTypes)), "event types"),
            ];
            return lists.Where(static l => !string.IsNullOrEmpty(l.List.Value))
                .Select(static l => $"{l.List.Path} is a value; it is a list of {l.Of}, e.g. [ \"{l.List.Value}\" ].");
        }

        /// <summary>
        /// Filters not numbered 0, 1, 2 and so on, as an environment variable can name them (<c>Beryllium__Filters__5__Name</c>).
        /// They bind by position, so the trace file and the handler's own settings would be looked for under another number.
        /// </summary>
        private IEnumerable<string> FilterKeys()
        {
            string[] keys = [.. configuration?.GetSection($"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Filters)}").GetChildren().Select(static f => f.Key) ?? []];
            if (keys.Select(static (key, i) => key == i.ToString(System.Globalization.CultureInfo.InvariantCulture)).All(static inPlace => inPlace))
            {
                return [];
            }
            return [$"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Filters)} has the keys {string.Join(", ", keys)}; filters are numbered 0, 1, 2 and so on, without gaps."];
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