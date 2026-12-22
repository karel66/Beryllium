using Beryllium.Handlers;

namespace Beryllium.Options
{
    /// <summary>
    /// Checks every Beryllium setting at startup. It fails when Host is missing, when there is no filter or a filter has
    /// no name or base DN, when filter names repeat or hold characters a file name cannot, when the monitor's credentials are half configured, its user is not an LDAP DN or its password does
    /// not decrypt on this computer, when the WriterAccount is not an LDAP DN or has a password that does not decrypt, when
    /// a filter's handler assembly is missing, does not load, has no single handler class or (with <paramref name="services"/>)
    /// no constructor the service can call, when a filter's base DN is not a DN or its object classes can match nothing, when a PasswordAttributes name is blank or has spaces around it, or when the connection, Handlers, Pool or
    /// Metrics settings are out of range. With <paramref name="configuration"/>, it also refuses keys in the Credentials and
    /// WriterAccount sections other than User and Password: a misspelt key binds nothing, so the account would quietly be
    /// anonymous, or the writer account would lose its password (no write-back) or its DN (no loopback prevention). It
    /// also refuses an ObjectClass given as one value, which binds nothing either.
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
                .. ObjectClassValues(),
                .. UnknownAccountKeys(nameof(BerylliumOptions.Credentials)),
                .. UnknownAccountKeys(nameof(BerylliumOptions.WriterAccount)),
                .. options.Credentials?.Problems($"{BerylliumOptions.SectionName}:Credentials", "monitor account") ?? [],
                .. options.WriterAccount?.Problems($"{BerylliumOptions.SectionName}:WriterAccount", "writer account", passwordRequired: false) ?? [],
            ];
            problems.AddRange(options.Handlers.Problems().Select(static p => $"{BerylliumOptions.SectionName}:Handlers: {p}"));
            problems.AddRange(options.Filters.SelectMany((f, i) => f.Problems(i, this._loader, options.Handlers.Path, services, options.CanWriteBack)));
            problems.AddRange(options.Metrics.Problems().Select(static p => $"{BerylliumOptions.SectionName}:Metrics: {p}"));
            problems.AddRange(options.Pool.Problems().Select(static p => $"{BerylliumOptions.SectionName}:Pool: {p}"));
            if (options.PasswordAttributes.Any(static a => string.IsNullOrWhiteSpace(a) || a.Trim() != a || BerylliumOptions.CanonicalAttribute(a).Length == 0))
            {
                problems.Add($"{BerylliumOptions.SectionName}:PasswordAttributes: names must not be blank or begin or end with spaces. " +
                    "Such a name matches no attribute, so the values of the one meant would be reported, logged and spooled.");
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
        /// Filters whose ObjectClass is one value instead of a list (<c>"ObjectClass": "inetOrgPerson"</c>): it binds to
        /// nothing, so the filter would quietly report every class.
        /// </summary>
        private IEnumerable<string> ObjectClassValues()
        {
            return configuration?.GetSection($"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Filters)}").GetChildren()
                .Select(static f => f.GetSection(nameof(FilterOptions.ObjectClass)))
                .Where(static c => !string.IsNullOrEmpty(c.Value))
                .Select(static c => $"{c.Path} is a value; it is a list of class names, e.g. [ \"{c.Value}\" ].") ?? [];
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
            if (!string.IsNullOrEmpty(section.Value))
            {
                return [$"{section.Path} is a value; an account is a section with User and Password."];
            }
            return section.GetChildren()
                .Where(c => !AccountKeys.Contains(c.Key, StringComparer.OrdinalIgnoreCase))
                .Select(c => $"{c.Path} is not a setting; an account has only User and Password.");
        }
    }
}